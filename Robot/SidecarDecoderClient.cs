using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace RandySDR
{
    public sealed class SidecarDecoderClient : IDigitalDecoder
    {
        private const string ClipPathToken = "{clipPath}";
        private const string SampleRateToken = "{sampleRate}";
        private const string VoicePathToken = "{voicePath}";
        private static readonly Regex AnsiEscape = new(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);
        private readonly Func<RobotConfig> _getConfig;
        private readonly Action<SidecarDiagnostic>? _logDiagnostic;

        public SidecarDecoderClient(Func<RobotConfig> getConfig, Action<SidecarDiagnostic>? logDiagnostic = null)
        {
            _getConfig = getConfig;
            _logDiagnostic = logDiagnostic;
        }

        public bool IsEnabled
        {
            get
            {
                RobotConfig config = _getConfig();
                return !string.IsNullOrWhiteSpace(config.DigitalDecoderExecutablePath)
                    || !string.IsNullOrWhiteSpace(config.DsdFmeExecutablePath)
                    || !string.IsNullOrWhiteSpace(config.MultimonNgExecutablePath);
            }
        }

        public bool CanDecode(SignalKind signalKind) => ResolveSettings(_getConfig(), signalKind) != null;

        public SidecarDiagnostic DescribeSkipped(long clipId, SignalKind signalKind, string wavPath,
            string outcome, string reason)
        {
            SidecarSettings? settings = ResolveSettings(_getConfig(), signalKind);
            return new SidecarDiagnostic
            {
                ClipId = clipId, SignalKind = signalKind, InputPath = wavPath,
                Route = settings == null ? "NotConfigured" : settings.IsFallback ? "Fallback" : settings.Profile.ToString(),
                Profile = settings?.Profile, ExecutablePath = settings?.ExecutablePath,
                Outcome = outcome, Reason = reason
            };
        }

        public static string GetPresetArguments(SidecarProfile profile) => profile switch
        {
            SidecarProfile.Custom => ClipPathToken,
            // DSD-FME synthesizes only silence with "-o null"; "-o -" streams audio to stdout instead of the speakers.
            SidecarProfile.DsdFme => $"-i \"{ClipPathToken}\" -o - -s {SampleRateToken} -w \"{VoicePathToken}\"",
            SidecarProfile.MultimonNg =>
                $"-c -e -u -a POCSAG512 -a POCSAG1200 -a POCSAG2400 -a FLEX -a FLEX_NEXT " +
                $"-a AFSK1200 -a AFSK2400 -a AFSK2400_2 -a AFSK2400_3 -a DTMF --json -t raw \"{ClipPathToken}\"",
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };

        public Task<DigitalDecodeResult?> DecodeAsync(string wavPath, CancellationToken cancellationToken) =>
            DecodeAsync(wavPath, null, null, cancellationToken);

        public Task<DigitalDecodeResult?> DecodeAsync(string wavPath, SignalKind signalKind,
            CancellationToken cancellationToken) => DecodeAsync(wavPath, (SignalKind?)signalKind, null, cancellationToken);

        public Task<DigitalDecodeResult?> DecodeAsync(string wavPath, SignalKind signalKind, long clipId,
            CancellationToken cancellationToken) => DecodeAsync(wavPath, (SignalKind?)signalKind,
                new DigitalDecodeContext(clipId, null, null, null), cancellationToken);

        public Task<DigitalDecodeResult?> DecodeAsync(string wavPath, SignalKind signalKind, DigitalDecodeContext context,
            CancellationToken cancellationToken) => DecodeAsync(wavPath, (SignalKind?)signalKind, context, cancellationToken);

        private async Task<DigitalDecodeResult?> DecodeAsync(string wavPath, SignalKind? signalKind, DigitalDecodeContext? context,
            CancellationToken cancellationToken)
        {
            var diagnostic = new SidecarDiagnostic
            {
                ClipId = context?.ClipId, SignalKind = signalKind, InputPath = wavPath,
                ClassifierSignalKind = context?.ClassifierSignalKind, SignalClassifierConfidence = context?.SignalClassifierConfidence,
                ClipDurationSeconds = context?.ClipDurationSeconds
            };
            var elapsed = Stopwatch.StartNew();
            string? temporaryInputPath = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                RobotConfig config = _getConfig();
                SidecarSettings? settings = ResolveSettings(config, signalKind);
                if (settings == null)
                    throw new DigitalDecoderException(DigitalDecodeFailure.NotConfigured,
                        signalKind == null ? "No decoder executable is configured."
                            : $"No decoder profile is configured for {signalKind} clips.");

                diagnostic.Profile = settings.Profile;
                diagnostic.Route = settings.IsFallback ? "Fallback" : settings.Profile.ToString();
                diagnostic.ExecutablePath = Path.GetFullPath(settings.ExecutablePath);
                string? validationError = RobotConfig.ValidateDigitalDecoderSettings(settings.ExecutablePath,
                    settings.Profile, settings.Arguments, config.DigitalDecoderTimeoutSeconds);
                if (validationError != null) throw new InvalidOperationException(validationError);

                string inputPath = wavPath;
                if (settings.Profile is SidecarProfile.DsdFme or SidecarProfile.MultimonNg)
                {
                    ReadWavMetadata(wavPath, diagnostic);
                    if (settings.Profile == SidecarProfile.DsdFme)
                        ValidateDsdFmeInput(wavPath);
                    else
                    {
                        temporaryInputPath = PrepareMultimonNgInput(wavPath, diagnostic);
                        inputPath = temporaryInputPath;
                    }
                }

                return await ExecuteAsync(config, settings, inputPath, diagnostic, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (diagnostic.Outcome == "Started")
                    diagnostic.Outcome = ex is OperationCanceledException ? "Cancelled"
                        : ex is DigitalDecoderException decoderException ? decoderException.Failure.ToString()
                        : diagnostic.ProcessStarted ? "ExecutionFailed" : "PreflightRejected";
                diagnostic.Reason ??= SanitizeTail(ex.Message);
                throw;
            }
            finally
            {
                try
                {
                    if (temporaryInputPath != null && File.Exists(temporaryInputPath))
                        File.Delete(temporaryInputPath);
                }
                finally
                {
                    diagnostic.ElapsedMilliseconds = elapsed.ElapsedMilliseconds;
                    _logDiagnostic?.Invoke(diagnostic);
                }
            }
        }

        private static async Task<DigitalDecodeResult?> ExecuteAsync(RobotConfig config, SidecarSettings settings,
            string wavPath, SidecarDiagnostic diagnostic, CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = diagnostic.ExecutablePath!,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            IReadOnlyList<string> template = TokenizeArguments(settings.Arguments);
            bool audioOnStdout = false;
            string? voicePath = null;
            if (settings.Profile == SidecarProfile.DsdFme)
            {
                audioOnStdout = template.Zip(template.Skip(1)).Any(pair => pair is ("-o", "-"));
                if (template.Any(token => token.Contains(VoicePathToken, StringComparison.Ordinal)))
                    voicePath = Path.Combine(Path.GetTempPath(), "RandySDR-voice-" + Guid.NewGuid().ToString("N") + ".wav");
            }
            foreach (string argument in template)
            {
                string resolved = argument;
                if (settings.Profile == SidecarProfile.DsdFme)
                    resolved = resolved.Replace(SampleRateToken,
                        diagnostic.InputSampleRate!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        StringComparison.Ordinal);
                // The temporary input is headerless PCM; also covers saved templates that still say "-t wav".
                if (settings.Profile == SidecarProfile.MultimonNg && resolved == "wav"
                    && startInfo.ArgumentList.LastOrDefault() == "-t")
                    resolved = "raw";
                if (voicePath != null)
                    resolved = resolved.Replace(VoicePathToken, voicePath, StringComparison.Ordinal);
                startInfo.ArgumentList.Add(resolved.Replace(ClipPathToken, wavPath, StringComparison.Ordinal));
            }
            diagnostic.Arguments = SanitizeArguments(startInfo.ArgumentList);

            bool keepVoice = false;
            try
            {
                DigitalDecodeResult? decoded = await RunProcessAsync(config, settings, startInfo, audioOnStdout,
                    diagnostic, cancellationToken).ConfigureAwait(false);
                if (voicePath != null && decoded is { Quality: DigitalDecodeQuality.Decoded, IsEncrypted: false }
                    && HasAudio(voicePath))
                {
                    keepVoice = true;
                    return decoded with { VoiceWavPath = voicePath };
                }
                return decoded;
            }
            finally
            {
                if (!keepVoice && voicePath != null && File.Exists(voicePath))
                    File.Delete(voicePath);
            }
        }

        private static bool HasAudio(string path)
        {
            if (!File.Exists(path)) return false;
            try
            {
                using var reader = new WaveFileReader(path);
                var buffer = new byte[8192];
                int count;
                while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                    if (buffer.AsSpan(0, count).IndexOfAnyExcept((byte)0) >= 0) return true;
                return false;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or FormatException or InvalidDataException)
            {
                return false;
            }
        }

        private static async Task<DigitalDecodeResult?> RunProcessAsync(RobotConfig config, SidecarSettings settings,
            ProcessStartInfo startInfo, bool audioOnStdout, SidecarDiagnostic diagnostic,
            CancellationToken cancellationToken)
        {
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                throw new InvalidOperationException("The digital decoder process did not start.");
            diagnostic.ProcessStarted = true;

            Task<string> stdoutTask = audioOnStdout
                ? DiscardOutputAsync(process.StandardOutput.BaseStream)
                : ReadProcessOutputAsync(process.StandardOutput.BaseStream);
            Task<string> stderrTask = ReadProcessOutputAsync(process.StandardError.BaseStream);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(config.DigitalDecoderTimeoutSeconds));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                diagnostic.TimedOut = !cancellationToken.IsCancellationRequested;
                try
                {
                    if (!process.HasExited)
                    {
                        diagnostic.KillAttempted = true;
                        process.Kill(entireProcessTree: true);
                        diagnostic.KillSucceeded = true;
                    }
                }
                catch (InvalidOperationException)
                {
                    diagnostic.KillSucceeded = false;
                }

                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
                diagnostic.ExitCode = process.ExitCode;
                string timedOutStdout = await stdoutTask.ConfigureAwait(false);
                diagnostic.StdoutEmpty = string.IsNullOrWhiteSpace(timedOutStdout);
                diagnostic.StdoutTail = SanitizeTail(timedOutStdout, removeBannerArt: true);
                diagnostic.StderrTail = SanitizeTail(await stderrTask.ConfigureAwait(false), removeBannerArt: true);
                cancellationToken.ThrowIfCancellationRequested();
                throw new DigitalDecoderException(DigitalDecodeFailure.TimedOut,
                    $"{settings.Profile} exceeded its {config.DigitalDecoderTimeoutSeconds}-second per-clip timeout.");
            }

            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            diagnostic.ExitCode = process.ExitCode;
            diagnostic.StdoutEmpty = string.IsNullOrWhiteSpace(stdout);
            diagnostic.StdoutTail = SanitizeTail(stdout, removeBannerArt: true);
            diagnostic.StderrTail = SanitizeTail(stderr, removeBannerArt: true);
            cancellationToken.ThrowIfCancellationRequested();
            string output = stdout + Environment.NewLine + stderr;
            if (process.ExitCode != 0)
            {
                diagnostic.Outcome = "NonZeroExit";
                if (LooksLikeUnsupportedInput(output))
                    throw new DigitalDecoderException(DigitalDecodeFailure.UnsupportedInput,
                        $"{settings.Profile} rejected the WAV input; see sidecar diagnostics.");
                throw new InvalidOperationException($"Digital decoder exited with code {process.ExitCode}; see sidecar diagnostics.");
            }

            if (settings.Profile == SidecarProfile.DsdFme)
            {
                return RecordResult(diagnostic, ParseDsdFmeOutput(output), string.IsNullOrWhiteSpace(output));
            }
            if (settings.Profile == SidecarProfile.MultimonNg)
            {
                return RecordResult(diagnostic, ParseMultimonNgOutput(output), string.IsNullOrWhiteSpace(output));
            }

            if (string.IsNullOrWhiteSpace(stdout))
            {
                diagnostic.Outcome = "EmptyStdout";
                throw new InvalidOperationException("Digital decoder returned no JSON result on stdout.");
            }
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            options.Converters.Add(new JsonStringEnumConverter());
            DigitalDecodeResult? result = JsonSerializer.Deserialize<DigitalDecodeResult>(stdout, options);
            if (result == null)
                throw new InvalidOperationException("Digital decoder returned an empty JSON result.");
            if (!Enum.IsDefined(result.Protocol))
                throw new InvalidDataException("Digital decoder returned an unsupported protocol value.");
            return RecordResult(diagnostic, result, false);
        }

        private static DigitalDecodeResult RecordResult(SidecarDiagnostic diagnostic, DigitalDecodeResult result, bool emptyOutput)
        {
            diagnostic.Protocol = result.Protocol;
            diagnostic.IsEncrypted = result.Quality is DigitalDecodeQuality.PartialSync or DigitalDecodeQuality.NoDecode
                ? null : result.IsEncrypted;
            bool identified = result.Protocol != DigitalProtocol.Unknown || result.IsEncrypted
                || result.Slot != null || !string.IsNullOrWhiteSpace(result.ColorCodeOrNac)
                || !string.IsNullOrWhiteSpace(result.TalkgroupOrId);
            diagnostic.Outcome = emptyOutput ? "EmptyOutput"
                : result.Quality == DigitalDecodeQuality.PartialSync ? "PartialSync"
                : result.Quality == DigitalDecodeQuality.NoDecode ? "NoDecode"
                : result.IsEncrypted ? "Encrypted" : identified ? "Decoded" : "NoDecode";
            return result;
        }

        public static DigitalDecodeResult ParseDsdFmeOutput(string output)
        {
            string text = AnsiEscape.Replace(output ?? "", "");
            const string crcErrorPattern = @"\bCRC\s*(?:[:=]\s*)?(?:ERR(?:OR)?|FAIL(?:ED)?)\b";
            const string crcValidPattern = @"\bCRC\s*(?:[:=]\s*)?(?:OK|PASS(?:ED)?|GOOD|VALID)\b";
            bool crcError = Regex.IsMatch(text, crcErrorPattern, RegexOptions.IgnoreCase);
            string metadataText = text;
            if (crcError)
            {
                // Real DMR/NXDN traffic has occasional CRC errors but never prints "CRC OK". A code repeated on
                // several error-free sync lines is as trustworthy; noise does not repeat one.
                string[] lines = text.Split('\n');
                string[] clean = lines.Where(line => !Regex.IsMatch(line, crcErrorPattern, RegexOptions.IgnoreCase)
                    && !line.Contains("FEC ERR", StringComparison.OrdinalIgnoreCase)).ToArray();
                static string SyncCode(string line) => Regex.Match(line,
                    @"sync:.*\b(?:Color\s*Code|NAC(?:/CC)?|RAN)\s*[=:]?\s*([0-9A-F]+)",
                    RegexOptions.IgnoreCase).Groups[1].Value;
                var common = clean.Select(SyncCode).Where(code => code.Length > 0).GroupBy(code => code)
                    .OrderByDescending(group => group.Count()).FirstOrDefault();
                metadataText = string.Join("\n", common?.Count() >= 3
                    // A corrupted line must not supply a different code than the established one.
                    ? clean.Where(line => SyncCode(line) is var code && (code.Length == 0 || code == common.Key))
                    : clean.Where(line => Regex.IsMatch(line, crcValidPattern, RegexOptions.IgnoreCase)));
            }
            string protocolText = string.IsNullOrWhiteSpace(metadataText) ? text : metadataText;
            DigitalProtocol protocol = Regex.IsMatch(protocolText, @"\bDMR\b", RegexOptions.IgnoreCase)
                ? DigitalProtocol.DMR
                : Regex.IsMatch(protocolText, @"\bP25(?:P[12])?\b", RegexOptions.IgnoreCase)
                    ? DigitalProtocol.P25
                    : Regex.IsMatch(protocolText, @"\bNXDN\b", RegexOptions.IgnoreCase)
                        ? DigitalProtocol.NXDN
                        : Regex.IsMatch(protocolText, @"\bYSF\b|Yaesu System Fusion", RegexOptions.IgnoreCase)
                            ? DigitalProtocol.YSF : DigitalProtocol.Unknown;

            // DSD-FME prints P25 NACs as hex ("NAC/CC: 29A"); noise matches report a NAC without a known protocol.
            const string nacPattern = @"\bNAC(?:/CC)?\s*(?:=|:|\[)?\s*(0x[0-9A-F]+|[0-9A-F]+)\b";
            const string colorCodePattern = @"\bColor\s*Code\s*(?:=|:|\[)?\s*(0x[0-9A-F]+|\d+)";
            string? colorCodeOrNac = protocol switch
            {
                DigitalProtocol.Unknown => null,
                DigitalProtocol.P25 => Capture(metadataText, nacPattern) ?? Capture(metadataText, colorCodePattern),
                _ => Capture(metadataText, colorCodePattern) ?? Capture(metadataText, nacPattern)
            };
            int? slot = int.TryParse(Capture(metadataText, @"\bSLOT\s*(?:=|:)?\s*(\d+)", 1), out int parsedSlot)
                ? parsedSlot : null;
            string? talkgroupOrId = Capture(metadataText,
                @"\b(?:TGT|TG|TALKGROUP|TARGET|GROUP)\s*(?:=|:|\[)?\s*(0x[0-9A-F]+|\d+)");
            bool encrypted = Regex.IsMatch(metadataText,
                @"(?<!un)\bencrypted\b|\bencryption\s+(?:enabled|on)\b|\bprivacy\s+(?:enabled|on)\b",
                RegexOptions.IgnoreCase);
            if (!encrypted)
            {
                // 0 and P25's 0x80 both mean unencrypted. Weak signals garble some headers, so take the majority.
                int[] algorithms = Regex.Matches(metadataText,
                        @"\bALG(?:\s*ID)?\s*(?:=|:|\[)\s*(?:0x)?([0-9A-F]+)\b", RegexOptions.IgnoreCase)
                    .Select(match => int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out int id) ? id : 0)
                    .ToArray();
                int clear = algorithms.Count(id => id == 0 || id == 0x80 && protocol == DigitalProtocol.P25);
                encrypted = algorithms.Length - clear > clear;
            }

            bool validMetadata = colorCodeOrNac != null || talkgroupOrId != null || encrypted;
            bool syncObserved = Regex.IsMatch(text, @"(?<!no )\bsync\s*[:=]\s*[+-]?\s*(?:DMR|P25|NXDN|YSF)\b",
                RegexOptions.IgnoreCase);
            DigitalDecodeQuality quality = validMetadata ? DigitalDecodeQuality.Decoded
                : crcError || syncObserved ? DigitalDecodeQuality.PartialSync : DigitalDecodeQuality.NoDecode;
            string summary = quality switch
            {
                DigitalDecodeQuality.Decoded => crcError
                    ? "DSD-FME output parsed; CRC errors also observed."
                    : "DSD-FME decoder output parsed.",
                DigitalDecodeQuality.PartialSync => crcError
                    ? "Partial sync; CRC error, no validated frame metadata."
                    : "Partial sync; no validated frame metadata.",
                _ => "No valid frame or sync metadata detected."
            };
            // A lone "VOICE"/VC1 line is usually a corrupted burst; a real call runs through VC2-VC6.
            if (quality == DigitalDecodeQuality.Decoded && Regex.IsMatch(text, @"\bCSBK\b")
                && !Regex.IsMatch(text, @"\bVC[2-6]\b|\bVLC\b"))
                summary += " Control/data frames only; no voice traffic.";
            return new DigitalDecodeResult(protocol, colorCodeOrNac, slot, talkgroupOrId, encrypted,
                summary, quality);
        }

        public static DigitalDecodeResult ParseMultimonNgOutput(string output)
        {
            string text = AnsiEscape.Replace(output ?? "", "");
            DigitalProtocol protocol = DigitalProtocol.Unknown;
            string? identifier = null;
            bool encrypted = false;
            var summaries = new List<string>();

            void AddRecord(string record, string? protocolText = null, string? recordId = null,
                string? message = null, bool isEncrypted = false)
            {
                DigitalProtocol detected = ProtocolFromText(protocolText ?? record);
                if (protocol == DigitalProtocol.Unknown && detected != DigitalProtocol.Unknown)
                    protocol = detected;
                identifier ??= recordId ?? Capture(record,
                    @"\b(?:Address|Capcode|CAPCODE|ID)\s*(?:=|:)\s*([A-Za-z0-9_-]+)");
                encrypted |= isEncrypted || Regex.IsMatch(record, @"\bencrypted\b|\bprivacy\s+(?:on|enabled)\b",
                    RegexOptions.IgnoreCase);
                string summary = (message ?? record).Trim();
                if (summary.Length > 0 && summaries.Count < 8 && !summaries.Contains(summary, StringComparer.Ordinal))
                    summaries.Add(summary.Length > 400 ? summary[..400] : summary);
            }

            void ReadJson(JsonElement element)
            {
                if (element.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in element.EnumerateArray()) ReadJson(item);
                    return;
                }
                if (element.ValueKind != JsonValueKind.Object) return;

                string raw = element.ToString();
                string? protocolText = JsonText(element, "protocol", "demodulator", "demod", "type", "mode");
                string? recordId = JsonText(element, "capcode", "address", "talkgroup", "talkgroupId", "id");
                string? message = JsonText(element, "message", "msg", "text", "data", "payload");
                bool isEncrypted = JsonBool(element, "encrypted", "isEncrypted", "privacy");
                if (ProtocolFromText(protocolText ?? raw) == DigitalProtocol.Unknown
                    && recordId == null && message == null && !isEncrypted) return;
                AddRecord(raw, protocolText, recordId, message, isEncrypted);
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
                ReadJson(document.RootElement);
            }
            catch (JsonException)
            {
                foreach (string line in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length == 0) continue;
                    try
                    {
                        using JsonDocument document = JsonDocument.Parse(trimmed);
                        ReadJson(document.RootElement);
                    }
                    catch (JsonException)
                    {
                        if (ProtocolFromText(trimmed) != DigitalProtocol.Unknown)
                            AddRecord(trimmed);
                    }
                }
            }

            string summaryText = summaries.Count == 0
                ? "Multimon-NG completed; no data decode reported."
                : string.Join(" | ", summaries);
            if (summaryText.Length > 2000) summaryText = summaryText[..2000];
            return new DigitalDecodeResult(protocol, null, null, identifier, encrypted, summaryText);
        }

        public static IReadOnlyList<string> TokenizeArguments(string template)
        {
            var arguments = new List<string>();
            var current = new StringBuilder();
            bool quoted = false, tokenStarted = false;
            for (int i = 0; i < template.Length;)
            {
                int slashCount = 0;
                while (i < template.Length && template[i] == '\\')
                {
                    slashCount++;
                    i++;
                }

                if (i < template.Length && template[i] == '"')
                {
                    current.Append('\\', slashCount / 2);
                    if ((slashCount & 1) != 0)
                    {
                        current.Append('"');
                        i++;
                    }
                    else if (quoted && i + 1 < template.Length && template[i + 1] == '"')
                    {
                        current.Append('"');
                        i += 2;
                    }
                    else
                    {
                        quoted = !quoted;
                        tokenStarted = true;
                        i++;
                    }
                    continue;
                }

                current.Append('\\', slashCount);
                if (i >= template.Length) break;
                char value = template[i++];
                if (char.IsWhiteSpace(value) && !quoted)
                {
                    if (tokenStarted)
                    {
                        arguments.Add(current.ToString());
                        current.Clear();
                        tokenStarted = false;
                    }
                }
                else
                {
                    current.Append(value);
                    tokenStarted = true;
                }
            }

            if (quoted) throw new FormatException("Decoder argument template has an unmatched quote.");
            if (tokenStarted) arguments.Add(current.ToString());
            return arguments;
        }

        public static SidecarProfile? ResolveProfile(RobotConfig config, SignalKind? signalKind)
        {
            if (signalKind.HasValue && signalKind.Value is not (SignalKind.DigitalVoice or SignalKind.DataBurst))
                return null;
            if (signalKind == SignalKind.DataBurst && !string.IsNullOrWhiteSpace(config.MultimonNgExecutablePath))
                return SidecarProfile.MultimonNg;
            if (signalKind == SignalKind.DigitalVoice && !string.IsNullOrWhiteSpace(config.DsdFmeExecutablePath))
                return SidecarProfile.DsdFme;
            if (string.IsNullOrWhiteSpace(config.DigitalDecoderExecutablePath)
                || !Enum.IsDefined(config.SidecarProfile)) return null;
            if (signalKind == SignalKind.DataBurst && config.SidecarProfile != SidecarProfile.Custom
                && config.SidecarProfile != SidecarProfile.MultimonNg) return null;
            if (signalKind == SignalKind.DigitalVoice && config.SidecarProfile != SidecarProfile.Custom
                && config.SidecarProfile != SidecarProfile.DsdFme) return null;
            return config.SidecarProfile;
        }

        public static SidecarRoute? ResolveRoute(RobotConfig config, SignalKind signalKind)
        {
            SidecarSettings? settings = ResolveSettings(config, signalKind);
            return settings == null ? null : new SidecarRoute(settings.Profile, settings.IsFallback,
                Path.GetFullPath(settings.ExecutablePath), TokenizeArguments(settings.Arguments));
        }

        private static SidecarSettings? ResolveSettings(RobotConfig config, SignalKind? signalKind)
        {
            SidecarProfile? profile = ResolveProfile(config, signalKind);
            if (profile == null) return null;
            bool dedicatedRoute = profile == SidecarProfile.DsdFme && signalKind == SignalKind.DigitalVoice
                    && !string.IsNullOrWhiteSpace(config.DsdFmeExecutablePath)
                || profile == SidecarProfile.MultimonNg && signalKind == SignalKind.DataBurst
                    && !string.IsNullOrWhiteSpace(config.MultimonNgExecutablePath);
            string executablePath = profile switch
            {
                SidecarProfile.DsdFme when signalKind == SignalKind.DigitalVoice
                    && !string.IsNullOrWhiteSpace(config.DsdFmeExecutablePath) => config.DsdFmeExecutablePath.Trim(),
                SidecarProfile.MultimonNg when signalKind == SignalKind.DataBurst
                    && !string.IsNullOrWhiteSpace(config.MultimonNgExecutablePath) => config.MultimonNgExecutablePath.Trim(),
                _ => config.DigitalDecoderExecutablePath.Trim()
            };
            string arguments = profile == SidecarProfile.Custom || !dedicatedRoute
                ? config.DigitalDecoderArguments
                : GetPresetArguments(profile.Value);
            return new SidecarSettings(profile.Value, executablePath, arguments, !dedicatedRoute);
        }

        private static string? JsonText(JsonElement element, params string[] names)
        {
            foreach (JsonProperty property in element.EnumerateObject())
                if (names.Contains(property.Name, StringComparer.OrdinalIgnoreCase)
                    && property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    return property.Value.ToString();
            return null;
        }

        private static bool JsonBool(JsonElement element, params string[] names)
        {
            foreach (JsonProperty property in element.EnumerateObject())
            {
                if (!names.Contains(property.Name, StringComparer.OrdinalIgnoreCase)) continue;
                if (property.Value.ValueKind == JsonValueKind.True) return true;
                if (property.Value.ValueKind == JsonValueKind.String
                    && Regex.IsMatch(property.Value.GetString() ?? "", @"^(?:true|yes|on|encrypted)$",
                        RegexOptions.IgnoreCase)) return true;
            }
            return false;
        }

        private static DigitalProtocol ProtocolFromText(string text)
        {
            if (Regex.IsMatch(text, @"\bPOCSAG(?:\d+)?\b", RegexOptions.IgnoreCase)) return DigitalProtocol.POCSAG;
            if (Regex.IsMatch(text, @"\bFLEX(?:_NEXT)?\b", RegexOptions.IgnoreCase)) return DigitalProtocol.FLEX;
            if (Regex.IsMatch(text, @"\bAFSK\d*|AX\.25\b", RegexOptions.IgnoreCase)) return DigitalProtocol.AFSK;
            if (Regex.IsMatch(text, @"\bDTMF\b", RegexOptions.IgnoreCase)) return DigitalProtocol.DTMF;
            return DigitalProtocol.Unknown;
        }

        // Multimon-NG reads WAV through an external SoX, which silently yields no audio; raw 22.05 kHz s16le is read directly.
        private static string PrepareMultimonNgInput(string wavPath, SidecarDiagnostic diagnostic)
        {
            if (!File.Exists(wavPath))
                throw new DigitalDecoderException(DigitalDecodeFailure.UnsupportedInput, "The WAV clip is unavailable.");
            string temporaryPath = Path.Combine(Path.GetTempPath(), "RandySDR-multimon-" + Guid.NewGuid().ToString("N") + ".raw");
            try
            {
                using (var source = new WaveFileReader(wavPath))
                {
                    if (source.WaveFormat.Channels != 1)
                        throw new DigitalDecoderException(DigitalDecodeFailure.UnsupportedInput,
                            "Multimon-NG file input requires mono WAV audio.");
                }

                using var audio = new AudioFileReader(wavPath);
                ISampleProvider provider = audio;
                if (audio.WaveFormat.SampleRate != 22_050)
                    provider = new WdlResamplingSampleProvider(provider, 22_050);
                var pcm = new SampleToWaveProvider16(provider);
                using (var output = File.Create(temporaryPath))
                {
                    var buffer = new byte[8192];
                    int count;
                    while ((count = pcm.Read(buffer, 0, buffer.Length)) > 0)
                        output.Write(buffer, 0, count);
                    diagnostic.TemporaryWavCreated = true;
                    diagnostic.TemporarySampleRate = 22_050;
                    diagnostic.TemporaryChannels = 1;
                    diagnostic.TemporaryDurationSeconds = output.Length / (22_050d * 2);
                }
                return temporaryPath;
            }
            catch (DigitalDecoderException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or InvalidDataException)
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                throw new DigitalDecoderException(DigitalDecodeFailure.UnsupportedInput,
                    "Multimon-NG requires a readable mono WAV clip.", ex);
            }
        }

        private sealed record SidecarSettings(SidecarProfile Profile, string ExecutablePath, string Arguments, bool IsFallback);

        [DllImport("kernel32.dll")]
        private static extern uint GetConsoleOutputCP();

        [DllImport("kernel32.dll")]
        private static extern uint GetOEMCP();

        private static async Task<string> DiscardOutputAsync(Stream stream)
        {
            await stream.CopyToAsync(Stream.Null).ConfigureAwait(false);
            return "";
        }

        private static async Task<string> ReadProcessOutputAsync(Stream stream)
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer).ConfigureAwait(false);
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            uint codePage = GetConsoleOutputCP();
            if (codePage is 0 or 65001) codePage = GetOEMCP();
            if (codePage is 0 or 65001) codePage = 437;
            return DecodeProcessOutput(buffer.ToArray(), Encoding.GetEncoding((int)codePage));
        }

        private static string DecodeProcessOutput(byte[] bytes, Encoding fallback)
        {
            try { return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
            catch (DecoderFallbackException) { return fallback.GetString(bytes); }
        }

        private static void ReadWavMetadata(string path, SidecarDiagnostic diagnostic)
        {
            if (!File.Exists(path))
                throw new DigitalDecoderException(DigitalDecodeFailure.UnsupportedInput, "The WAV clip is unavailable.");
            try
            {
                using var reader = new WaveFileReader(path);
                diagnostic.InputSampleRate = reader.WaveFormat.SampleRate;
                diagnostic.InputChannels = reader.WaveFormat.Channels;
                diagnostic.InputDurationSeconds = reader.TotalTime.TotalSeconds;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or InvalidDataException)
            {
                throw new DigitalDecoderException(DigitalDecodeFailure.UnsupportedInput, "The WAV clip is not readable.", ex);
            }
        }

        private static string[] SanitizeArguments(IEnumerable<string> arguments)
        {
            var result = new List<string>();
            bool redactNext = false;
            foreach (string argument in arguments)
            {
                if (redactNext)
                {
                    result.Add("[REDACTED]");
                    redactNext = false;
                    continue;
                }
                redactNext = Regex.IsMatch(argument, @"^--?(?:password|passwd|token|secret|api[-_]?key|authorization)$",
                    RegexOptions.IgnoreCase);
                result.Add(SanitizeTail(argument));
            }
            return result.ToArray();
        }

        private static string SanitizeTail(string value, bool removeBannerArt = false)
        {
            string text = AnsiEscape.Replace(value, "");
            text = Regex.Replace(text, @"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F-\x9F]", "");
            if (removeBannerArt)
            {
                text = Regex.Replace(text, @"[\u2500-\u259F]", "");
                text = string.Join("\n", text.Split('\n')
                    .Where(line => !string.IsNullOrWhiteSpace(line)
                        && !Regex.IsMatch(line, @"^\s*(?:[+|_*=/\\~#<>-]\s*){3,}$"))
                    .Select(line => line.Trim()));
            }
            text = Regex.Replace(text, @"(?i)\bBearer\s+[A-Za-z0-9._~+/\-]+=*", "Bearer [REDACTED]");
            text = Regex.Replace(text,
                @"(?i)(\b(?:password|passwd|token|secret|api[-_]?key|authorization)\b[""']?\s*[:=]\s*[""']?)([^\s,""'}]+)",
                "$1[REDACTED]");
            text = Regex.Replace(text, @"(?i)([a-z][a-z0-9+.-]*://)[^/\s@]+@", "$1[REDACTED]@");
            string[] lines = text.Split('\n');
            text = string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 20)));
            if (text.Length > 2048) text = text[^2048..];
            int start = 0;
            while (Encoding.UTF8.GetByteCount(text.AsSpan(start)) > 2048)
                start += char.IsSurrogatePair(text, start) ? 2 : 1;
            return text[start..];
        }

        private static void ValidateDsdFmeInput(string wavPath)
        {
            if (!File.Exists(wavPath))
                throw new DigitalDecoderException(DigitalDecodeFailure.UnsupportedInput, "The WAV clip is unavailable.");
            try
            {
                using var reader = new WaveFileReader(wavPath);
                if (reader.WaveFormat.Channels != 1 || reader.WaveFormat.SampleRate is not (48_000 or 96_000))
                    throw new DigitalDecoderException(DigitalDecodeFailure.UnsupportedInput,
                        "DSD-FME file input requires mono 48 kHz or 96 kHz WAV audio.");
            }
            catch (DigitalDecoderException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
            {
                throw new DigitalDecoderException(DigitalDecodeFailure.UnsupportedInput,
                    "DSD-FME requires a readable mono 48 kHz or 96 kHz WAV file.", ex);
            }
        }

        private static string? Capture(string text, string pattern, int group = 1)
        {
            Match match = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[group].Value : null;
        }

        private static bool LooksLikeUnsupportedInput(string output) =>
            Regex.IsMatch(output, @"unsupported\s+(?:audio|input|wav)|invalid\s+wav|unsupported\s+sample\s+rate",
                RegexOptions.IgnoreCase);
    }
}
