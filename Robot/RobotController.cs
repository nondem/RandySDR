// RobotController - owns the automation pipeline: scanner events -> recorder -> analyzer -> (Whisper -> Ollama) -> lockout policy.
// Nothing here may block the scanner, the DSP thread or the UI thread; every slow step runs on a worker thread.
using System.Collections.Concurrent;
using System.Diagnostics;

namespace RandySDR
{
    public sealed class RobotController : IDisposable
    {
        private sealed record AiJob(long ClipId, string Path, double Hz, string Mode, long Key, bool ManualOverride);
        private sealed record AnalysisItem(ClipResult? Clip, double Hz = 0, string? SkipReason = null);

        private readonly Func<double> _stepHz;
        private readonly Func<ClipRow, CancellationToken, Task<string>>? _transcribe;
        private readonly IDigitalDecoder _digitalDecoder;
        private readonly ClipRecorder _recorder;
        private readonly BlockingCollection<AnalysisItem> _analysisQueue = new(new ConcurrentQueue<AnalysisItem>(), 500);
        private readonly AutoResetEvent _aiReady = new(false);
        private readonly object _aiSchedulingGate = new();
        private long _inFlightAiId;
        private readonly Thread _analysisThread, _aiThread;
        private readonly CancellationTokenSource _cts = new();
        private ReceiverPipeline? _pipeline;
        private SignalScanner? _scanner;
        private long _lockCounter = DateTime.UtcNow.Ticks;
        private Dictionary<long, DateTime> _activeKeys = new();
        private DateTime _lastPurge = DateTime.MinValue;
        private string? _loggedRecorderProblem;
        private long _lostAnalysisClips;
        private double _hangSeconds;
        private double _lockedHz;
        private readonly ConcurrentDictionary<long, bool> _digitalVoiceChannels = new();
        private readonly ConcurrentQueue<double> _newDigitalVoiceHz = new();
        public RobotLogger Logger { get; }

        public RobotConfig Config { get; }
        public RobotStore Store { get; }
        public WhisperTranscriber Whisper { get; }
        public OllamaClient Ollama { get; }
        public IDigitalDecoder DigitalDecoder => _digitalDecoder;
        public ClipRecorder Recorder => _recorder;
        public string AiStatus { get; private set; } = "";
        public int AiBacklog => Store.PendingAiCount();
        public long LostAnalysisClips => Interlocked.Read(ref _lostAnalysisClips);
        public bool ScreenerEnabled { get; set; }

        /// <summary>Raised from worker threads when clips or lockouts changed; marshal to the UI thread before touching controls.</summary>
        public event Action? Changed;

        public RobotController(RobotConfig config, RobotStore store, Func<double> stepHz)
            : this(config, store, stepHz, null)
        {
        }

        internal RobotController(RobotConfig config, RobotStore store, Func<double> stepHz,
            Func<string, CancellationToken, Task<string>>? transcribe)
            : this(config, store, stepHz, transcribe, null)
        {
        }

        internal RobotController(RobotConfig config, RobotStore store, Func<double> stepHz,
            Func<string, CancellationToken, Task<string>>? transcribe, IDigitalDecoder? digitalDecoder)
        {
            Config = config;
            Store = store;
            _stepHz = stepHz;
            Logger = new RobotLogger(config.ClipFolder, "robot-log.txt");
            _digitalDecoder = digitalDecoder ?? new SidecarDecoderClient(() => Config, Logger.LogSidecarDiagnostic);
            Whisper = new WhisperTranscriber(() => Config);
            _transcribe = transcribe != null ? (clip, ct) => transcribe(clip.Path, ct) : null;
            Ollama = new OllamaClient(() => Config);
            _recorder = new ClipRecorder(() => Config.ClipFolder, () => Config.MaxClipSeconds, () => Config.MinFreeGb,
                () => Config.SpeechEarlySkip, () => Config.SpeechEarlySkipSeconds,
                preRollSeconds: () => Config.PreRollSeconds, confirmationSeconds: () => Config.ConfirmationSeconds);
            _recorder.ClipCompleted += r =>
            {
                if (!_analysisQueue.TryAdd(new AnalysisItem(r)))
                {
                    Interlocked.Increment(ref _lostAnalysisClips);
                    Logger.LogError("RobotController", "Analysis queue full; clip not indexed", r.Path);
                }
                else
                {
                    Logger.LogInfo("ClipRecorder", $"Clip completed: {Path.GetFileName(r.Path)} ({r.Info.Hz / 1e6:F3} MHz)");
                }
            };
            _recorder.ClipDropped += (info, reason) => LogAutomaticSkip(info.Hz, reason);
            
            // Log startup for debugging
            Logger.LogInfo("RobotController", "RobotController initialized", 
                $"Clip folder: {config.ClipFolder}, Transcribe: {Config.Transcribe}, Classify: {Config.Classify}");
            _analysisThread = new Thread(AnalysisLoop) { IsBackground = true, Name = "RobotAnalysis" };
            _aiThread = new Thread(AiLoop) { IsBackground = true, Name = "RobotAi" };
            _analysisThread.Start();
            _aiThread.Start();
            RefreshLockoutCache();
        }

        // ---------- wiring ----------

        public void AttachPipeline(ReceiverPipeline? pipeline)
        {
            if (_pipeline != null && !ReferenceEquals(_pipeline, pipeline)) _pipeline.AudioTap = null;
            _pipeline = pipeline;
            ApplyConfig();
        }

        public void ApplyConfig()
        {
            _recorder.InvalidateSpeechSkip();
            _recorder.ClearPreRoll();
            if (!double.IsFinite(Config.PreRollSeconds) || Config.PreRollSeconds < 0 || Config.PreRollSeconds > 5)
                Logger.LogWarn("RobotController", "Invalid pre-roll duration; capture disabled", $"Expected 0 to 5 seconds, got {Config.PreRollSeconds}");
            if (!double.IsFinite(Config.ConfirmationSeconds) || Config.ConfirmationSeconds < 0 || Config.ConfirmationSeconds > 2)
                Logger.LogWarn("RobotController", "Invalid confirmation duration; using 0.25 seconds", $"Expected 0 to 2 seconds, got {Config.ConfirmationSeconds}");
            if (!double.IsFinite(Config.HangSeconds) || Config.HangSeconds < 0 || Config.HangSeconds > 10)
            {
                Logger.LogWarn("RobotController", "Invalid release hang; using zero",
                    $"Expected 0 to 10 seconds, got {Config.HangSeconds}");
                _hangSeconds = 0;
            }
            else _hangSeconds = Config.HangSeconds;
            if (_pipeline != null)
                _pipeline.AudioTap = _scanner != null && Config.RecordClips ? _recorder.Enqueue : null;
            if (!Config.RecordClips && _recorder.IsRecording) _recorder.End("recording-off");
            if (!Config.RecordClips) _recorder.PrepareTune(double.NaN);
        }

        public void AttachScanner(SignalScanner scanner)
        {
            if (ReferenceEquals(_scanner, scanner)) return;
            if (_scanner != null) DetachScanner(_scanner);
            _scanner = scanner;
            scanner.SignalLocked += OnSignalLocked;
            scanner.SignalReleased += OnSignalReleased;
            scanner.TuneStarting += _recorder.PrepareTune;
            scanner.TuneCompleted += _recorder.CompleteTune;
            scanner.AdditionalReleaseHoldSeconds = () => _hangSeconds;
            scanner.ExtraLockout = IsAutoLockedOut;
            ApplyConfig();
        }

        public void DetachScanner(SignalScanner scanner)
        {
            if (!ReferenceEquals(_scanner, scanner)) return;
            scanner.SignalLocked -= OnSignalLocked;
            scanner.SignalReleased -= OnSignalReleased;
            scanner.TuneStarting -= _recorder.PrepareTune;
            scanner.TuneCompleted -= _recorder.CompleteTune;
            scanner.AdditionalReleaseHoldSeconds = null;
            _recorder.PrepareTune(double.NaN);
            scanner.ExtraLockout = null;
            _scanner = null;
            if (_recorder.IsRecording) _recorder.End("scan-stopped");
            ApplyConfig();
        }

        private Func<string> _modeProvider = () => "";
        public void SetModeProvider(Func<string> p) => _modeProvider = p;

        private void OnSignalLocked(double hz, double db)
        {
            if (!Config.RecordClips || _pipeline == null) return;
            double? seconds = ScreenerEnabled && double.IsFinite(Config.ScreenerSeconds)
                && Config.ScreenerSeconds is >= 4 and <= 30 ? Config.ScreenerSeconds : null;
            if (ScreenerEnabled && seconds == null)
                Logger.LogWarn("ScreenerBot", "Invalid screening duration; continuing without screening",
                    $"Duration: {Config.ScreenerSeconds}; expected 4 to 30 seconds");
            _lockedHz = hz;
            _recorder.Begin(new ClipInfo(Interlocked.Increment(ref _lockCounter), hz, _modeProvider(), db, _stepHz()), seconds);
        }

        private void OnSignalReleased(double hz) => _recorder.End("released");

        /// <summary>Call when scanning stops, the device closes, or the user takes manual control.</summary>
        public void EndRecording(string reason) => _recorder.End(reason);

        public void LogAutomaticSkip(double hz, string reason)
        {
            if (!_analysisQueue.TryAdd(new AnalysisItem(null, hz, reason)))
                Logger.LogWarn("RobotController", "Skip diagnostic queue full", $"{hz / 1e6:F4} MHz: {reason}");
        }

        /// <summary>Why the scanner should leave the locked channel now (the clip is kept), or null to stay.</summary>
        public string? AutoReleaseReason
        {
            get
            {
                if (!_recorder.IsRecording) return null;
                if (_recorder.StaleInterferenceDue) return "interference";
                if (Config.SpeechEarlySkip && _recorder.SpeechSkipDue) return "no-speech";
                if (Config.EarlySkip && _recorder.SquelchInactiveFor(Config.EarlySkipSeconds)) return "squelch-inactive";
                if (!ScreenerEnabled) return null;
                // Digital voice sounds like noise, so only the decoder can vouch for it.
                if (Config.NoSpeechReleaseSeconds > 0 && _recorder.NoSpeechFor(Config.NoSpeechReleaseSeconds)
                    && !_digitalVoiceChannels.ContainsKey(LockoutPolicy.ChannelKey(_lockedHz, _stepHz())))
                    return "no-voice";
                return Config.MaxDwellSeconds > 0 && _recorder.LockAgeSeconds >= Config.MaxDwellSeconds
                    ? "max-dwell" : null;
            }
        }

        /// <summary>A channel the decoder has just found clear digital voice on, so the scanner can stop avoiding it.</summary>
        public bool TryTakeDigitalVoiceChannel(out double hz) => _newDigitalVoiceHz.TryDequeue(out hz);

        // ---------- lockouts ----------

        public bool IsAutoLockedOut(double hz)
        {
            if (Config.LockoutMode == AutoLockoutMode.Off) return false;
            var keys = Volatile.Read(ref _activeKeys);
            return keys.TryGetValue(LockoutPolicy.ChannelKey(hz, _stepHz()), out var expiry) && expiry > DateTime.UtcNow;
        }

        public void RefreshLockoutCache()
        {
            Store.ExpireLockouts(DateTime.UtcNow);
            var keys = Store.Lockouts("active").GroupBy(l => l.Key)
                .ToDictionary(g => g.Key, g => g.Max(l => l.ExpiresUtc));
            Volatile.Write(ref _activeKeys, keys);
        }

        public void AcceptSuggestion(long lockoutId)
        {
            Store.SetLockoutStatus(lockoutId, "active", DateTime.UtcNow);
            Store.Log("accept-lockout", lockoutId, "user accepted");
            RefreshLockoutCache();
            Changed?.Invoke();
        }

        public void RestoreLockout(long lockoutId, string status = "restored")
        {
            Store.SetLockoutStatus(lockoutId, status, DateTime.UtcNow);
            Store.Log(status + "-lockout", lockoutId, "user");
            RefreshLockoutCache();
            Changed?.Invoke();
        }

        private void EvaluateLockout(long key, double hz)
        {
            if (Config.LockoutMode == AutoLockoutMode.Off || Store.HasOpenLockout(key)) return;
            var now = DateTime.UtcNow;
            var history = Store.History(key, now - LockoutPolicy.Window);
            bool voice = Store.HasVoice(key, now.AddDays(-30));
            if (!LockoutPolicy.ShouldPropose(history, voice, now, out var reason)) return;

            bool auto = Config.LockoutMode == AutoLockoutMode.Auto;
            Store.AddLockout(key, hz, reason, auto ? "active" : "suggested", now,
                auto ? LockoutPolicy.AutoCooldown : null);
            Store.Log(auto ? "auto-lockout" : "suggest-lockout", key, $"{hz / 1e6:F4} MHz: {reason}");
            RefreshLockoutCache();
        }

        // ---------- user actions on clips ----------

        public void SetStar(long clipId, bool star)
        {
            Store.SetStar(clipId, star);
            if (star && Store.GetClip(clipId) is { } clip)
                RestoreChannelLockouts(clip.Key);
            Changed?.Invoke();
        }

        private void RestoreChannelLockouts(long key)
        {
            foreach (var l in Store.Lockouts("suggested", "active").Where(l => l.Key == key))
                Store.SetLockoutStatus(l.Id, "restored", DateTime.UtcNow);
            RefreshLockoutCache();
        }

        /// <summary>"This was wrong": junk becomes voice (and its channel is released from lockouts); anything else becomes noise.</summary>
        public void MarkWrong(long clipId)
        {
            var c = Store.GetClip(clipId);
            if (c == null) return;
            bool wasJunk = c.EndReason.StartsWith("screened-", StringComparison.Ordinal)
                || c.Class is "CARRIER" or "NOISE" or "TONE" or "SHORT";
            Store.SetWrong(clipId, true);
            Store.SetClass(clipId, wasJunk ? "VOICE" : "NOISE");
            if (wasJunk && c.Status is "non-voice" or "transcript-junk") Store.SetStatus(clipId, "needs-review");
            Store.Log("user-correction", c.Key, $"clip {clipId}: {c.Class} -> {(wasJunk ? "VOICE" : "NOISE")}");
            if (c.EndReason.StartsWith("screened-", StringComparison.Ordinal))
                Store.Log("screener-correction", c.Key, $"clip {clipId}: {c.EndReason} marked wrong");
            if (wasJunk) RestoreChannelLockouts(c.Key);
            else RefreshLockoutCache();
            Changed?.Invoke();
        }

        public void DeleteClip(long clipId)
        {
            var c = Store.GetClip(clipId);
            if (c == null || c.Deleted) return;
            try { File.Delete(c.Path); }
            catch (DirectoryNotFoundException) { }
            Store.MarkDeleted(clipId);
            Changed?.Invoke();
        }

        public void Reprocess(long clipId)
        {
            var c = Store.GetClip(clipId);
            if (c == null || c.Deleted || !File.Exists(c.Path)) return;
            QueueAi(c.Id);
            Changed?.Invoke();
        }

        private void QueueAi(long clipId)
        {
            lock (_aiSchedulingGate)
            {
                if (_inFlightAiId == clipId) return;
                Store.QueueAi(clipId);
            }
            _aiReady.Set();
        }

        // ---------- workers ----------

        private void AnalysisLoop()
        {
            try
            {
                Logger.LogInfo("RobotController", "Analysis loop started");
                foreach (var item in _analysisQueue.GetConsumingEnumerable())
                {
                    try 
                    { 
                        if (item.Clip is { } clip) ProcessClip(clip);
                        else Logger.LogInfo("ScreenerBot", $"Automatically skipped {item.Hz / 1e6:F4} MHz",
                            item.SkipReason == "confirmation-silence" ? item.SkipReason : $"{item.SkipReason}; channel cooling down");
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _lostAnalysisClips);
                        Logger.LogError("RobotController", "Clip processing failed", $"{item.Clip?.Path ?? item.SkipReason}: {ex.Message}");
                    }
                }
            }
            finally { Logger.LogInfo("RobotController", "Analysis loop stopped"); }
        }

        private void ProcessClip(ClipResult r)
        {
            long key = LockoutPolicy.ChannelKey(r.Info.Hz, r.Info.ScanStepHz ?? _stepHz());
            ClipMetrics? m = null;
            if (!r.Deleted && Config.AnalyzeClips)
            {
                var options = new ClipAnalyzerOptions(Config.TriageMinSpeechSeconds, Config.TriageMinSpeechRatio, Config.TriageMaxCarrierRatio);
                m = ClipAnalyzer.AnalyzeFile(r.Path, options);
            }
            SignalClassificationResult? signalClassification = null;
            if (!r.Deleted && (Config.Transcribe || DigitalDecoder.IsEnabled) && _transcribe is null && File.Exists(r.Path)
                && (r.SignalKind is null or SignalKind.Unknown))
            {
                try { signalClassification = SignalClassifier.ClassifyFile(r.Path); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException)
                {
                    Logger.LogWarn("SignalClassifier", "Audio screening failed; allowing transcription",
                        $"Clip: {Path.GetFileName(r.Path)}; {ex.Message}");
                    signalClassification = null;
                }
            }
            SignalKind? signalKind = r.SignalKind is null or SignalKind.Unknown
                ? signalClassification?.Kind ?? r.SignalKind
                : r.SignalKind;
            SignalClues? clues = r.Deleted ? null : ReadClues(r.Path, r.Info.Mode);
            if (clues?.NoiseOnly == true) signalKind = SignalKind.Noise;
            bool classifierAllowsTranscription = signalClassification?.ShouldTranscribe
                ?? WhisperTranscriber.ShouldTranscribe(signalKind);
            bool whisperBlocked = !WhisperTranscriber.ShouldTranscribe(signalKind);
            bool decoderConfigured = signalKind.HasValue
                && signalKind.Value is (SignalKind.DigitalVoice or SignalKind.DataBurst)
                && DigitalDecoder.CanDecode(signalKind.Value);
            bool lowConfidence = !r.Deleted && decoderConfigured && File.Exists(r.Path)
                && IsBelowDecoderConfidence(signalClassification?.Confidence);
            bool decoderWork = !r.Deleted && decoderConfigured && File.Exists(r.Path) && !lowConfidence;
            bool gateSkipped = !r.Deleted && Config.Transcribe && whisperBlocked;
            string? decodeSummary = r.DecodeSummary;
            if (whisperBlocked && string.IsNullOrWhiteSpace(decodeSummary))
                decodeSummary = lowConfidence
                    ? LowConfidenceSummary(signalClassification!.Confidence, Config.DigitalDecoderMinConfidence)
                    : SignalSkipSummary(signalKind, decoderWork, decoderConfigured, File.Exists(r.Path));
            bool screened = r.EndReason.StartsWith("screened-", StringComparison.Ordinal);
            bool transcribe = !r.Deleted && Config.Transcribe && (_transcribe != null || classifierAllowsTranscription)
                && !whisperBlocked;
            // The classifier only guesses; the decoder decides whether an unrecognised signal is digital.
            bool probe = !r.Deleted && File.Exists(r.Path)
                && (signalKind == SignalKind.CarrierSpur || signalKind == SignalKind.Unknown && Config.Transcribe)
                && DigitalDecoder.CanDecode(SignalKind.DigitalVoice);
            bool queueAi = transcribe || decoderWork || probe;
            string? gateStatus = !r.Deleted && whisperBlocked && !decoderWork && !probe
                && signalKind is (SignalKind.DigitalVoice or SignalKind.DataBurst)
                    ? (lowConfidence ? "decode-low-confidence" : File.Exists(r.Path) ? "decode-unavailable" : "decode-unsupported")
                    : gateSkipped && !decoderWork ? "transcription-skipped" : null;
            long id = Store.InsertClip(r, m, key, queueAi, signalClassification);
            if (clues != null) Store.SetClues(id, clues.Describe());
            if (signalKind != null || decodeSummary != null || gateStatus != null)
                Store.SetDecodeMetadata(id, signalKind, decodeSummary, gateStatus);
            if (gateStatus is "decode-unavailable" or "decode-unsupported" or "decode-low-confidence")
                LogSkippedDigitalDecode(id, signalKind!.Value, r.Path, signalClassification?.Kind,
                    signalClassification?.Confidence, r.DurationSec,
                    gateStatus == "decode-low-confidence" ? "LowConfidence"
                        : gateStatus == "decode-unavailable" ? "NotConfigured" : "UnsupportedInput",
                    gateStatus == "decode-low-confidence" ? decodeSummary!
                        : gateStatus == "decode-unavailable" ? "No decoder route configured for this signal kind."
                        : "The WAV clip is unavailable.");

            if (m != null)
            {
                Logger.LogInfo("ClipAnalyzer", $"Analysis complete: {Path.GetFileName(r.Path)}", 
                    $"Class: {m.Class}, RMS: {m.RmsDb:F1}dB, Speech: {m.SpeechSec:F2}s ({m.SpeechRatio:P0}), Tone: {m.ToneRatio:P0}");
            }
            else
            {
                Logger.LogDebug("ClipAnalyzer", "Analysis skipped", $"Clip ID: {id}; {(r.Deleted ? "deleted" : "disabled")}");
            }

            bool voiceish = m != null && m.Class is ClipClass.Voice or ClipClass.Uncertain && m.SpeechSec > 0.3;
            if (screened)
            {
                Logger.LogInfo("ScreenerBot", $"Filtered {r.Info.Hz / 1e6:F4} MHz", r.EndReason);
            }
            if (queueAi)
            {
                _aiReady.Set();
                Logger.LogInfo("RobotController", transcribe ? "Queued for transcription" : "Queued for digital decode",
                    $"Clip ID: {id}, Class: {m?.Class}, Signal: {signalKind}");
            }
            if (gateSkipped)
            {
                Logger.LogInfo("SignalClassifier", "Skipped Whisper for suspected non-voice audio",
                    $"Clip ID: {id}, Signal: {signalKind}, Confidence: {signalClassification?.Confidence:P0}");
            }
            if ((!queueAi || probe && !transcribe) && !screened)
            {
                if (voiceish && !Config.Transcribe && gateStatus == null) Store.SetStatus(id, "transcription-disabled");
                if (m != null && m.Class != ClipClass.Voice)
                {
                    EvaluateLockout(key, r.Info.Hz);
                    Logger.LogDebug("LockoutPolicy", $"Lockout evaluation triggered", $"Key: {key}, Class: {m.Class}");
                }
            }
            
            Changed?.Invoke();
        }

        private SignalClues? ReadClues(string path, string mode)
        {
            if (!File.Exists(path)) return null;
            try { return SignalClueAnalyzer.AnalyzeFile(path, mode); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException
                or NotSupportedException or FormatException)
            {
                Logger.LogWarn("SignalClues", "Clue analysis failed", $"Clip: {Path.GetFileName(path)}; {ex.Message}");
                return null;
            }
        }

        private static string SignalSkipSummary(
            SignalKind? kind, bool decoderQueued = false, bool decoderConfigured = false, bool inputAvailable = true) => kind switch
        {
            SignalKind.DigitalVoice => decoderQueued ? "Digital voice (decoder queued)"
                : !inputAvailable ? "UnsupportedInput: digital voice WAV is unavailable."
                : !decoderConfigured ? "Digital voice (WAV saved; no decoder configured)"
                : "Digital voice (un-decoded)",
            SignalKind.DataBurst => decoderQueued ? "Data burst (decoder queued)"
                : !inputAvailable ? "UnsupportedInput: data-burst WAV is unavailable."
                : !decoderConfigured ? "Data burst (WAV saved; no decoder configured)"
                : "Data burst (un-decoded)",
            SignalKind.CarrierSpur => "Suspected carrier spur (skipped Whisper)",
            SignalKind.Noise => "Noise only; no signal found (skipped Whisper)",
            _ => "Suspected non-voice signal (skipped Whisper)"
        };

        private bool IsBelowDecoderConfidence(double? confidence)
        {
            double threshold = Config.DigitalDecoderMinConfidence;
            if (!double.IsFinite(threshold) || threshold is < 0 or > 1)
                throw new InvalidOperationException("Digital decoder minimum confidence must be between 0 and 1.");
            return confidence is double value && value < threshold;
        }

        private static string LowConfidenceSummary(double confidence, double threshold) =>
            $"Low classifier confidence ({confidence:P0} < {threshold:P0}); decoder skipped. Re-run AI to override.";

        private void LogSkippedDigitalDecode(long clipId, SignalKind kind, string path,
            SignalKind? classifierKind, double? confidence, double durationSeconds, string outcome, string reason)
        {
            SidecarDiagnostic diagnostic = DigitalDecoder is SidecarDecoderClient sidecar
                ? sidecar.DescribeSkipped(clipId, kind, path, outcome, reason)
                : new SidecarDiagnostic { ClipId = clipId, SignalKind = kind, InputPath = path, Outcome = outcome, Reason = reason };
            diagnostic.ClassifierSignalKind = classifierKind;
            diagnostic.SignalClassifierConfidence = confidence;
            diagnostic.ClipDurationSeconds = durationSeconds;
            Logger.LogSidecarDiagnostic(diagnostic);
        }

        private static string FormatDigitalDecodeSummary(DigitalDecodeResult result)
        {
            bool partial = result.Quality is DigitalDecodeQuality.PartialSync or DigitalDecodeQuality.NoDecode;
            var details = new List<string> { result.Protocol.ToString(),
                partial ? (result.Quality == DigitalDecodeQuality.PartialSync ? "Partial sync" : "No decode")
                    : result.IsEncrypted ? "Encrypted" : "Clear" };
            if (partial)
            {
                if (!string.IsNullOrWhiteSpace(result.Summary)) details.Add(result.Summary.Trim());
                return string.Join(" | ", details);
            }
            if (!string.IsNullOrWhiteSpace(result.ColorCodeOrNac))
            {
                string label = result.Protocol == DigitalProtocol.DMR ? "Color Code "
                    : result.Protocol == DigitalProtocol.P25 ? "NAC " : "Color Code/NAC ";
                details.Add(label + result.ColorCodeOrNac.Trim());
            }
            if (result.Slot is int slot) details.Add("Slot " + slot);
            if (!string.IsNullOrWhiteSpace(result.TalkgroupOrId)) details.Add("ID " + result.TalkgroupOrId.Trim());
            if (!string.IsNullOrWhiteSpace(result.Summary)) details.Add(result.Summary.Trim());
            return string.Join(" | ", details);
        }

        // Runs on the AI thread between jobs, so it works even when no clips are arriving
        // (a paused recorder would otherwise never purge).
        private void Maintain()
        {
            var problem = _recorder.LastError;
            if ((problem == null) != (_loggedRecorderProblem == null))
            {
                if (problem != null) Logger.LogWarn("ClipRecorder", problem);
                else Logger.LogInfo("ClipRecorder", "Recording resumed");
                _loggedRecorderProblem = problem;
                Changed?.Invoke();
            }

            if (DateTime.UtcNow - _lastPurge <= TimeSpan.FromHours(6)) return;
            _lastPurge = DateTime.UtcNow;
            try
            {
                var removed = Store.PurgeAudio(Config.VoiceRetentionDays, Config.CarrierRetentionDays, DateTime.UtcNow);
                Logger.LogInfo("RobotController", "Audio purge completed", $"{removed} clips removed");
                if (removed > 0) Changed?.Invoke();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                Logger.LogError("RobotController", "Audio purge failed", ex.Message);
            }
        }

        private void AiLoop()
        {
            try
            {
                Logger.LogInfo("RobotController", "AI loop started");
                while (!_cts.IsCancellationRequested)
                {
                    try
                    {
                        Maintain();
                        (ClipRow Clip, int Attempts, bool ManualOverride)? pending;
                        lock (_aiSchedulingGate)
                        {
                            pending = Store.NextAiClip(DateTime.UtcNow);
                            _inFlightAiId = pending?.Clip.Id ?? 0;
                        }
                        if (pending == null)
                        {
                            WaitHandle.WaitAny(new[] { _aiReady, _cts.Token.WaitHandle }, TimeSpan.FromSeconds(5));
                            continue;
                        }
                        var (clip, attempts, manualOverride) = pending.Value;
                        var job = new AiJob(clip.Id, clip.Path, clip.Hz, clip.Mode, clip.Key, manualOverride);
                        try
                        {
                            RunAi(job, _cts.Token).GetAwaiter().GetResult();
                        }
                        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            AiStatus = "AI error: " + ex.Message;
                            Store.ScheduleAiRetry(job.ClipId, attempts,
                                ex is FileNotFoundException or DirectoryNotFoundException ? "audio-unavailable" : "ai-failed", DateTime.UtcNow);
                            Logger.LogError("RobotController", "AI processing failed", $"Clip ID: {job.ClipId}: {ex.Message}");
                        }
                        finally
                        {
                            lock (_aiSchedulingGate) _inFlightAiId = 0;
                        }
                        Changed?.Invoke();
                    }
                    catch (Microsoft.Data.Sqlite.SqliteException ex)
                    {
                        AiStatus = "AI database error: " + ex.Message;
                        Logger.LogError("RobotController", "AI queue database error", ex.Message);
                        Changed?.Invoke();
                        _cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                    }
                }
            }
            catch (OperationCanceledException) 
            { 
                Logger.LogInfo("RobotController", "AI loop stopped");
            }
        }

        private async Task RunAi(AiJob job, CancellationToken ct)
        {
            var clipInfo = Store.GetClip(job.ClipId);
            if (clipInfo is null || clipInfo.Deleted)
            {
                Logger.LogWarn("RobotController", "AI job skipped; clip not available", 
                    $"Clip ID: {job.ClipId}, Exists: {File.Exists(job.Path)}");
                return;
            }
            var fileName = Path.GetFileName(job.Path);
            SignalKind? kind = clipInfo.SignalKind;
            string? decodeSummary = clipInfo.DecodeSummary;
            if (!File.Exists(job.Path))
            {
                if (!WhisperTranscriber.ShouldTranscribe(kind))
                {
                    Store.SetDecodeMetadata(job.ClipId, kind,
                        "UnsupportedInput: the retained WAV clip is unavailable.", "decode-unsupported");
                    Logger.LogWarn("SidecarDecoderClient", "Digital decode skipped; WAV clip is unavailable",
                        $"Clip ID: {job.ClipId}; {job.Path}");
                    if (kind is SignalKind.DigitalVoice or SignalKind.DataBurst)
                        LogSkippedDigitalDecode(job.ClipId, kind.Value, job.Path, clipInfo.ClassifierSignalKind,
                            clipInfo.SignalClassifierConfidence, clipInfo.DurationSec, "UnsupportedInput",
                            "The WAV clip is unavailable.");
                    return;
                }
                throw new FileNotFoundException("Clip audio is unavailable.", job.Path);
            }

            if (clipInfo.Clues is null && ReadClues(job.Path, clipInfo.Mode) is { } clues)
                Store.SetClues(job.ClipId, clues.Describe());
            // Re-run AI overrides the noise label.
            if (kind == SignalKind.Noise && job.ManualOverride)
            {
                kind = SignalKind.Unknown;
                decodeSummary = null;
                Store.SetDecodeMetadata(job.ClipId, kind, decodeSummary);
            }

            if (_transcribe is null && (kind is null or SignalKind.Unknown))
            {
                var classification = SignalClassifier.ClassifyFile(job.Path);
                kind = classification.Kind;
                Store.SetSignalClassification(job.ClipId, classification);
                clipInfo = clipInfo with { ClassifierSignalKind = classification.Kind, SignalClassifierConfidence = classification.Confidence };
                if (!WhisperTranscriber.ShouldTranscribe(kind) && string.IsNullOrWhiteSpace(decodeSummary))
                {
                    bool decoderConfigured = kind.HasValue
                        && kind.Value is (SignalKind.DigitalVoice or SignalKind.DataBurst)
                        && DigitalDecoder.CanDecode(kind.Value);
                    decodeSummary = SignalSkipSummary(kind, decoderConfigured, decoderConfigured);
                }
                Store.SetDecodeMetadata(job.ClipId, kind, decodeSummary);
            }
            DigitalDecodeResult? probed = null;
            if (kind is (SignalKind.Unknown or SignalKind.CarrierSpur) && DigitalDecoder.CanDecode(SignalKind.DigitalVoice))
            {
                probed = await ProbeDigital(job, clipInfo, ct).ConfigureAwait(false);
                if (probed != null) kind = SignalKind.DigitalVoice;
            }
            if (!WhisperTranscriber.ShouldTranscribe(kind))
            {
                if (probed == null && kind is (SignalKind.DigitalVoice or SignalKind.DataBurst) && !job.ManualOverride
                    && DigitalDecoder.CanDecode(kind.Value)
                    && IsBelowDecoderConfidence(clipInfo.ClassifierSignalKind == kind
                        ? clipInfo.SignalClassifierConfidence : null))
                {
                    string summary = LowConfidenceSummary(clipInfo.SignalClassifierConfidence!.Value,
                        Config.DigitalDecoderMinConfidence);
                    Store.SetDecodeMetadata(job.ClipId, kind, summary, "decode-low-confidence");
                    LogSkippedDigitalDecode(job.ClipId, kind.Value, job.Path, clipInfo.ClassifierSignalKind,
                        clipInfo.SignalClassifierConfidence, clipInfo.DurationSec, "LowConfidence", summary);
                    AiStatus = "Digital decode skipped: low classifier confidence";
                    return;
                }
                if (kind is (SignalKind.DigitalVoice or SignalKind.DataBurst) && DigitalDecoder.CanDecode(kind.Value))
                {
                    DigitalDecodeResult? result;
                    try
                    {
                        var context = new DigitalDecodeContext(job.ClipId, clipInfo.ClassifierSignalKind,
                            clipInfo.SignalClassifierConfidence, clipInfo.DurationSec);
                        result = probed ?? await DigitalDecoder.DecodeAsync(job.Path, kind.Value, context, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (DigitalDecoderException ex)
                    {
                        string status = ex.Failure switch
                        {
                            DigitalDecodeFailure.NotConfigured => "decode-unavailable",
                            DigitalDecodeFailure.TimedOut => "decode-timeout",
                            DigitalDecodeFailure.UnsupportedInput => "decode-unsupported",
                            _ => "decode-failed"
                        };
                        Store.SetDecodeMetadata(job.ClipId, kind,
                            $"{ex.Failure}: {ex.Message}", status);
                        if (ex.Failure != DigitalDecodeFailure.NotConfigured)
                            Logger.LogWarn("SidecarDecoderClient", $"Digital decode {ex.Failure}",
                                $"Clip ID: {job.ClipId}; {ex.Message}");
                        AiStatus = $"Digital decode {ex.Failure}";
                        return;
                    }
                    catch (Exception ex)
                    {
                        Store.SetDecodeMetadata(job.ClipId, kind,
                            $"Decode failed: {ex.Message}", "decode-failed");
                        throw;
                    }
                    if (result != null)
                    {
                        string decodedSummary = FormatDigitalDecodeSummary(result);
                        bool hasDecode = result.Quality == DigitalDecodeQuality.Decoded
                            || result.Quality == null && (result.Protocol != DigitalProtocol.Unknown
                                || !string.IsNullOrWhiteSpace(result.ColorCodeOrNac) || result.Slot != null
                                || !string.IsNullOrWhiteSpace(result.TalkgroupOrId) || result.IsEncrypted);
                        SignalKind decodedKind = !hasDecode ? kind.Value : result.Protocol switch
                        {
                            DigitalProtocol.POCSAG or DigitalProtocol.FLEX or DigitalProtocol.AFSK or DigitalProtocol.DTMF
                                => SignalKind.DataBurst,
                            DigitalProtocol.DMR or DigitalProtocol.P25 or DigitalProtocol.NXDN or DigitalProtocol.YSF
                                => SignalKind.DigitalVoice,
                            _ => kind.Value
                        };
                        string status = result.Quality == DigitalDecodeQuality.PartialSync ? "decode-partial-sync"
                            : !hasDecode ? "decode-no-result"
                            : result.IsEncrypted ? "decoded-encrypted" : "decoded";
                        // A clip awaiting voice transcription stays queued so a restart or failure retries it.
                        bool transcribeVoice = result.VoiceWavPath != null && Config.Transcribe
                            && hasDecode && !result.IsEncrypted;
                        if (!hasDecode && !result.IsEncrypted && kind == SignalKind.DigitalVoice && Config.Transcribe
                            && await TryRecoverAnalogSpeech(job, clipInfo, decodedSummary, ct).ConfigureAwait(false))
                            return;
                        Store.SetDecodeMetadata(job.ClipId, decodedKind, decodedSummary, transcribeVoice ? null : status);
                        if (hasDecode && !result.IsEncrypted && result.VoiceWavPath != null
                            && decodedKind == SignalKind.DigitalVoice)
                        {
                            _digitalVoiceChannels[job.Key] = true;
                            _newDigitalVoiceHz.Enqueue(job.Hz);
                        }
                        if (result.VoiceWavPath is { } voicePath)
                        {
                            try
                            {
                                if (transcribeVoice)
                                    await TranscribeDecodedVoice(job, clipInfo with { Path = voicePath }, ct)
                                        .ConfigureAwait(false);
                            }
                            finally
                            {
                                File.Delete(voicePath);
                            }
                        }
                        Logger.LogInfo("SidecarDecoderClient", hasDecode && result.IsEncrypted ? "Encrypted signal identified"
                            : hasDecode ? "Digital decode completed" : "No digital frame sync identified",
                            $"Clip ID: {job.ClipId}; {decodedSummary}");
                        AiStatus = hasDecode && result.IsEncrypted ? "Encrypted digital signal identified"
                            : hasDecode ? "Digital decode complete" : "No digital frame sync identified";
                    }
                    else
                    {
                        Store.SetDecodeMetadata(job.ClipId, kind, "Decoder returned no result for this clip.", "decode-no-result");
                    }
                }
                else
                {
                    bool digital = kind is SignalKind.DigitalVoice or SignalKind.DataBurst;
                    string summary = digital
                        ? SignalSkipSummary(kind, false, decoderConfigured: false)
                        : decodeSummary ?? SignalSkipSummary(kind);
                    Store.SetDecodeMetadata(job.ClipId, kind, summary,
                        digital ? "decode-unavailable" : "transcription-skipped");
                    if (digital)
                    {
                        AiStatus = "Digital decoder not configured";
                        LogSkippedDigitalDecode(job.ClipId, kind!.Value, job.Path, clipInfo.ClassifierSignalKind,
                            clipInfo.SignalClassifierConfidence, clipInfo.DurationSec, "NotConfigured",
                            "No decoder route configured for this signal kind.");
                    }
                }
                Logger.LogInfo("SignalClassifier", "Skipped Whisper on raw FM audio for non-analog signal",
                    $"Clip ID: {job.ClipId}, Signal: {kind}");
                return;
            }
            Logger.LogInfo("WhisperTranscriber", $"Starting transcription", $"{fileName} ({job.Hz / 1e6:F3} MHz)");
            
            WhisperTranscriptionResult? transcription = null;
            string text;
            if (_transcribe is null)
            {
                transcription = await Whisper.TranscribeWithDiagnosticsAsync(
                    clipInfo.Path, clipInfo.SquelchTailStartSec, kind, ct);
                text = transcription.Text;
            }
            else text = await _transcribe(clipInfo, ct);
            AiStatus = Whisper.Status;
            if (Store.GetClip(job.ClipId) is not { Deleted: false } current) return;
            if (text.Length == 0 && current.Transcript.Length > 0)
            {
                Store.SetStatus(job.ClipId, "transcribed");
                Logger.LogInfo("WhisperTranscriber", "Kept existing transcript", $"Clip ID: {job.ClipId}; new output was empty");
                return;
            }
            double durationSeconds = transcription?.DurationSeconds ?? clipInfo.DurationSec;
            double? voicedRatio = transcription?.VoicedRatio ?? clipInfo.SpeechRatio;
            if (WhisperTranscriber.IsJunkTranscript(text, durationSeconds, voicedRatio,
                transcription?.NoSpeechProbability, transcription?.AverageProbability, Config))
            {
                if (Store.SetRejectedTranscript(job.ClipId, text))
                {
                    Logger.LogInfo("WhisperTranscriber", "Transcript flagged as junk", $"Clip ID: {job.ClipId}: {text}");
                    return;
                }
                current = Store.GetClip(job.ClipId);
                if (current is null || current.Deleted) return;
                if (current.Transcript.Length > 0)
                {
                    Store.SetStatus(job.ClipId, "transcribed");
                    Logger.LogInfo("WhisperTranscriber", "Kept existing transcript", $"Clip ID: {job.ClipId}; new output was flagged as junk");
                    return;
                }
            }
            Store.SetTranscript(job.ClipId, text);

            if (text.Length == 0)
            {
                Logger.LogWarn("WhisperTranscriber", "No speech detected in transcript", 
                    $"{fileName}: transcription returned empty string");
                Store.SetStatus(job.ClipId, "no-speech");
                if (!clipInfo.EndReason.StartsWith("screened-", StringComparison.Ordinal))
                    EvaluateLockout(job.Key, job.Hz);
                return;
            }

            if (Store.GetClip(job.ClipId) is { Wrong: false, Deleted: false })
                RestoreChannelLockouts(job.Key);

            Logger.LogInfo("WhisperTranscriber", $"Transcription complete", 
                $"{fileName}: {text.Length} chars, {text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Count()} words");

            await ClassifyTranscript(job, text, ct);
        }

        /// <summary>
        /// The digital-voice guess is a heuristic; when the decoder finds no verified signal, keep the clip's
        /// audio if Whisper hears real words in it. Static comes back as captions or stray words.
        /// </summary>
        private async Task<bool> TryRecoverAnalogSpeech(AiJob job, ClipRow clip, string decodedSummary, CancellationToken ct)
        {
            WhisperTranscriptionResult? transcription = null;
            string text;
            if (_transcribe is null)
            {
                transcription = await Whisper.TranscribeWithDiagnosticsAsync(
                    clip.Path, clip.SquelchTailStartSec, SignalKind.AnalogVoice, ct).ConfigureAwait(false);
                text = transcription.Text;
            }
            else text = await _transcribe(clip, ct).ConfigureAwait(false);

            var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            bool speech = (words.Length >= 3 || words.Any(IsCallSign))
                && transcription?.AverageProbability is not < 0.5
                && !WhisperTranscriber.IsJunkTranscript(text, transcription?.DurationSeconds ?? clip.DurationSec,
                    transcription?.VoicedRatio, transcription?.NoSpeechProbability,
                    transcription?.AverageProbability, Config);
            if (!speech || Store.GetClip(job.ClipId) is not { Deleted: false }) return false;

            Store.SetDecodeMetadata(job.ClipId, SignalKind.AnalogVoice, decodedSummary + " | analog speech recovered");
            Store.SetTranscript(job.ClipId, text);
            RestoreChannelLockouts(job.Key);
            AiStatus = "Analog speech recovered";
            Logger.LogInfo("WhisperTranscriber", "Analog speech recovered from clip with no digital sync",
                $"Clip ID: {job.ClipId}; {text.Length} chars");
            await ClassifyTranscript(job, text, ct).ConfigureAwait(false);
            return true;
        }

        private static bool IsCallSign(string word) =>
            System.Text.RegularExpressions.Regex.IsMatch(word.Trim('.', ',', '!', '?'),
                @"^[AKNW][A-Z]?\d[A-Z]{1,3}$");

        /// <summary>Runs the voice decoder on an unrecognised clip; returns only a verified decode.</summary>
        private async Task<DigitalDecodeResult?> ProbeDigital(AiJob job, ClipRow clip, CancellationToken ct)
        {
            try
            {
                var context = new DigitalDecodeContext(job.ClipId, clip.ClassifierSignalKind,
                    clip.SignalClassifierConfidence, clip.DurationSec);
                var result = await DigitalDecoder.DecodeAsync(job.Path, SignalKind.DigitalVoice, context, ct)
                    .ConfigureAwait(false);
                if (result is { Quality: DigitalDecodeQuality.Decoded, Protocol: not DigitalProtocol.Unknown })
                    return result;
                if (result?.VoiceWavPath is { } voicePath) File.Delete(voicePath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Logger.LogWarn("SidecarDecoderClient", "Digital probe failed", $"Clip ID: {job.ClipId}; {ex.Message}");
            }
            return null;
        }

        private async Task TranscribeDecodedVoice(AiJob job, ClipRow voice, CancellationToken ct)
        {
            // Transcript rejection must not reclassify the clip as noise: the decoder proved it is real traffic.
            WhisperTranscriptionResult? transcription = null;
            string text;
            if (_transcribe is null)
            {
                transcription = await Whisper.TranscribeWithDiagnosticsAsync(voice.Path, null, ct);
                text = transcription.Text;
            }
            else text = await _transcribe(voice, ct);
            if (Store.GetClip(job.ClipId) is not { Deleted: false } current) return;
            if (text.Length == 0 || WhisperTranscriber.IsJunkTranscript(text,
                transcription?.DurationSeconds ?? voice.DurationSec, transcription?.VoicedRatio,
                transcription?.NoSpeechProbability, transcription?.AverageProbability, Config))
            {
                Store.SetStatus(job.ClipId, current.Transcript.Length > 0 ? "transcribed" : "decoded");
                Logger.LogInfo("WhisperTranscriber", "No usable speech in decoded digital voice",
                    $"Clip ID: {job.ClipId}: {text}");
                return;
            }
            Store.SetTranscript(job.ClipId, text);
            if (!current.Wrong) RestoreChannelLockouts(job.Key);
            Logger.LogInfo("WhisperTranscriber", "Transcribed decoded digital voice",
                $"Clip ID: {job.ClipId}: {text.Length} chars");
            await ClassifyTranscript(job, text, ct);
        }

        private async Task ClassifyTranscript(AiJob job, string text, CancellationToken ct)
        {
            var fileName = Path.GetFileName(job.Path);
            if (!Config.Classify)
            {
                Logger.LogDebug("RobotController", "Classification disabled; skipping Ollama call");
                return;
            }

            try
            {
                Logger.LogInfo("OllamaClient", $"Starting classification", 
                    $"{fileName}: {text.Length} chars to classify");
                
                var c = await Ollama.ClassifyAsync(text, job.Hz / 1e6, job.Mode, ct);
                
                if (c == null)
                {
                    Logger.LogWarn("OllamaClient", "Classification returned null", $"{fileName}");
                    Store.SetStatus(job.ClipId, "unclassified");
                    return;
                }

                Store.SetClassification(job.ClipId, c.Category, c.Urgency, c.Summary, c.Confidence);
                
                Logger.LogInfo("OllamaClient", $"Classification complete", 
                    $"{fileName}: {c.Category} (urgency {c.Urgency}, confidence {c.Confidence:P0})");
                Logger.LogDebug("OllamaClient", "Summary", c.Summary);
                Logger.LogDebug("OllamaClient", "Keywords", string.Join(", ", c.Keywords));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) 
            { 
                throw; 
            }
            catch (Exception ex)
            {
                // Provide helpful diagnostic message based on error type
                string errorMsg = ex.Message.Contains("timed out") 
                    ? $"Ollama timeout ({Config.OllamaTimeoutSeconds}s): server may be busy or slow"
                    : ex.Message.Contains("HTTP 404")
                        ? "Ollama API endpoint not found: check URL and server version"
                        : ex.Message.Contains("HTTP")
                            ? $"Ollama HTTP error: {ex.Message}"
                            : ex.Message.Contains("Cannot connect")
                                ? "Cannot connect to Ollama: is 'ollama serve' running?"
                                : "Ollama unavailable: " + ex.Message;
                
                AiStatus = errorMsg;
                Store.SetStatus(job.ClipId, "unclassified");
                Logger.LogError("OllamaClient", $"Classification failed", $"{errorMsg}");
            }
        }

        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (_pipeline != null) _pipeline.AudioTap = null;
            if (_scanner != null) DetachScanner(_scanner);
            _recorder.End("shutdown");
            _recorder.Dispose();
            _analysisQueue.CompleteAdding();
            _cts.Cancel();
            _aiReady.Set();
            bool analysisStopped = _analysisThread.Join(3000);
            bool aiStopped = _aiThread.Join(3000);
            void ReleaseResources()
            {
                Whisper.Dispose();
                Ollama.Dispose();
                Logger.Dispose();
                Store.Dispose();
                _analysisQueue.Dispose();
                _aiReady.Dispose();
                _cts.Dispose();
            }
            if (analysisStopped && aiStopped) ReleaseResources();
            else
            {
                System.Diagnostics.Debug.WriteLine("Robot workers are still stopping; resource cleanup deferred.");
                _ = Task.Run(() =>
                {
                    _analysisThread.Join();
                    _aiThread.Join();
                    ReleaseResources();
                });
            }
        }
    }
}
