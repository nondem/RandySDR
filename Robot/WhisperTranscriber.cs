// WhisperTranscriber - Whisper.net (CUDA when available) speech-to-text with a hallucination filter. Loads the model lazily; downloads it on first use.
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.IO.Compression;
using System.Text;
using Whisper.net;
using Whisper.net.Ggml;

namespace RandySDR
{
    public sealed record WhisperTranscriptionResult(
        string Text, double DurationSeconds, double VoicedRatio,
        double? NoSpeechProbability, double? AverageProbability);

    public sealed class WhisperTranscriber : IDisposable
    {
        private static readonly string[] HallucinationPhrases =
        {
            "thanks for watching", "thank you for watching", "subscribe", "please like", "[music]", "(music)",
            "[blank_audio]", "www.", "subtitles by", "amara.org", "i'm sorry"
        };
        private static readonly HashSet<string> KnownFillerPhrases = new(StringComparer.Ordinal)
        {
            "imsorry"
        };

        private readonly Func<RobotConfig> _config;
        private WhisperFactory? _factory;
        private string? _loadedModel;
        private readonly SemaphoreSlim _loadGate = new(1, 1);

        public string Status { get; private set; } = "Whisper idle";

        public WhisperTranscriber(Func<RobotConfig> config) => _config = config;

        private async Task<WhisperFactory> EnsureFactoryAsync(CancellationToken ct)
        {
            try
            {
                var cfg = _config();
                if (!Enum.TryParse<GgmlType>(cfg.WhisperModel, true, out var type)) type = GgmlType.LargeV3Turbo;
                string model = type.ToString();
                if (_factory != null && _loadedModel == model) return _factory;
                _factory?.Dispose();
                _factory = null;
                _loadedModel = null;
                string dir = Path.Combine(RobotConfig.DataDirectory, "models");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, $"ggml-{type}.bin".ToLowerInvariant());
                if (!File.Exists(file))
                {
                    Status = $"Downloading Whisper model {type}...";
                    var q = type == GgmlType.LargeV3Turbo ? QuantizationType.Q5_0 : QuantizationType.NoQuantization;
                    string tmp = file + ".part";
                    using (var src = await WhisperGgmlDownloader.Default.GetGgmlModelAsync(type, q, ct))
                    using (var dst = File.Create(tmp))
                        await src.CopyToAsync(dst, ct);
                    File.Move(tmp, file, true);
                }
                Status = "Loading Whisper model...";
                _factory = WhisperFactory.FromPath(file);
                _loadedModel = model;
                Status = "Whisper ready";
                return _factory;
            }
            catch
            {
                Status = "Whisper unavailable (model download/load failed)";
                throw;
            }
        }

        private WhisperProcessor BuildProcessor(WhisperFactory factory)
        {
            var cfg = _config();
            var b = factory.CreateBuilder()
                .WithLanguage(string.IsNullOrWhiteSpace(cfg.WhisperLanguage) ? "auto" : cfg.WhisperLanguage)
                .WithNoContext()
                .WithProbabilities()
                .WithNoSpeechThreshold((float)Math.Clamp(cfg.WhisperNoSpeechThreshold, 0, 1));
            if (cfg.WhisperThreads > 0) b = b.WithThreads(cfg.WhisperThreads);
            if (!string.IsNullOrWhiteSpace(cfg.WhisperPrompt)) b = b.WithPrompt(cfg.WhisperPrompt.Trim());
            return b.Build();
        }

        /// <summary>Transcribes a WAV clip. Returns an empty string when only hallucinations / silence were produced.</summary>
        public Task<string> TranscribeAsync(string wavPath, CancellationToken ct) =>
            TranscribeAsync(wavPath, (double?)null, ct);

        public Task<string> TranscribeAsync(string wavPath, SignalKind? signalKind, CancellationToken ct) =>
            ShouldTranscribe(signalKind) ? TranscribeAsync(wavPath, ct) : Task.FromResult("");

        public async Task<string> TranscribeAsync(string wavPath, double? squelchTailStartSec, CancellationToken ct) =>
            (await TranscribeWithDiagnosticsAsync(wavPath, squelchTailStartSec, ct)).Text;

        public Task<WhisperTranscriptionResult> TranscribeWithDiagnosticsAsync(
            string wavPath, double? squelchTailStartSec, SignalKind? signalKind, CancellationToken ct) =>
            ShouldTranscribe(signalKind)
                ? TranscribeWithDiagnosticsAsync(wavPath, squelchTailStartSec, ct)
                : Task.FromResult(new WhisperTranscriptionResult("", 0, 0, null, null));

        public static bool ShouldTranscribe(SignalKind? signalKind) =>
            signalKind is not (SignalKind.DigitalVoice or SignalKind.DataBurst or SignalKind.CarrierSpur or SignalKind.Noise);

        public async Task<WhisperTranscriptionResult> TranscribeWithDiagnosticsAsync(
            string wavPath, double? squelchTailStartSec, CancellationToken ct)
        {
            await _loadGate.WaitAsync(ct);
            try
            {
                ct.ThrowIfCancellationRequested();
                double noSpeechThreshold = _config().WhisperNoSpeechThreshold;
                if (!double.IsFinite(noSpeechThreshold) || noSpeechThreshold is < 0 or > 1)
                    throw new ArgumentOutOfRangeException(nameof(noSpeechThreshold));
                float[] pcm = PrepareAudio(Load16kMono(wavPath), 16000, squelchTailStartSec);
                if (pcm.Length == 0)
                {
                    Status = "No speech-like audio";
                    return new WhisperTranscriptionResult("", 0, 0, null, null);
                }
                double durationSeconds = pcm.Length / 16000d;
                double voicedRatio = SpeechSkipDetector.MeasureVoicedRatio(pcm, 16000);
                var factory = await EnsureFactoryAsync(ct);
                if (pcm.Length < 16000) Array.Resize(ref pcm, 16000);
                using var processor = BuildProcessor(factory);
                var lines = new List<string>();
                double? maxNoSpeechProbability = null;
                double probabilitySum = 0;
                int probabilityCount = 0;
                Status = "Transcribing...";
                await foreach (var seg in processor.ProcessAsync(pcm, ct))
                {
                    string t = seg.Text.Trim();
                    if (double.IsFinite(seg.NoSpeechProbability))
                        maxNoSpeechProbability = Math.Max(maxNoSpeechProbability ?? 0, seg.NoSpeechProbability);
                    if (!AcceptSegment(t, seg.NoSpeechProbability, noSpeechThreshold)) continue;
                    if (lines.Count > 0 && string.Equals(lines[^1], t, StringComparison.OrdinalIgnoreCase)) continue;
                    if (double.IsFinite(seg.Probability))
                    {
                        probabilitySum += seg.Probability;
                        probabilityCount++;
                    }
                    lines.Add(t);
                }
                Status = "Whisper ready";
                return new WhisperTranscriptionResult(
                    string.Join(" ", lines), durationSeconds, voicedRatio, maxNoSpeechProbability,
                    probabilityCount > 0 ? probabilitySum / probabilityCount : null);
            }
            catch { Status = "Whisper unavailable"; throw; }
            finally { _loadGate.Release(); }
        }

        public static float[] PrepareAudio(float[] samples, int sampleRate, double? squelchTailStartSec = null)
        {
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            if (samples.Any(sample => !float.IsFinite(sample)))
                throw new InvalidDataException("Audio contains a non-finite sample.");
            int end = samples.Length;
            if (squelchTailStartSec is double tail && double.IsFinite(tail) && tail >= 0
                && tail < samples.Length / (double)sampleRate)
            {
                int start = (int)(tail * sampleRate);
                if (end - start >= sampleRate * 2 &&
                    SignalScreen.Classify(samples[start..end], sampleRate) is ClipClass.Carrier or ClipClass.Noise or ClipClass.Tone)
                    end = Math.Min(end, start + sampleRate / 4);
            }

            int frame = Math.Max(1, sampleRate / 50);
            int first = -1, last = -1;
            for (int start = 0; start < end; start += frame)
            {
                int count = Math.Min(frame, end - start);
                double energy = 0;
                for (int i = start; i < start + count; i++) energy += (double)samples[i] * samples[i];
                if (energy / count <= 0.00000025) continue;
                if (first < 0) first = start;
                last = start + count;
            }
            if (first < 0) return Array.Empty<float>();
            int padding = sampleRate / 5;
            first = Math.Max(0, first - padding);
            end = Math.Min(end, last + padding);
            float[] trimmed = samples[first..end];
            int window = sampleRate * 2;
            for (int start = 0; start < trimmed.Length; start += window)
            {
                int count = Math.Min(window, trimmed.Length - start);
                if (count < sampleRate / 4 ||
                    SignalScreen.Classify(trimmed[start..(start + count)], sampleRate) is ClipClass.Voice or ClipClass.Uncertain)
                    return trimmed;
            }
            return Array.Empty<float>();
        }

        public static bool AcceptSegment(string text, double noSpeechProbability, double noSpeechThreshold)
        {
            if (string.IsNullOrWhiteSpace(text) || !double.IsFinite(noSpeechProbability) ||
                noSpeechProbability > noSpeechThreshold) return false;
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length < 80) return true;
            using var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, true))
                gzip.Write(bytes);
            return bytes.Length / (double)compressed.Length <= 2.4;
        }

        public static bool IsHallucination(string t)
        {
            string l = t.ToLowerInvariant();
            return HallucinationPhrases.Any(l.Contains);
        }

        public static bool IsJunkTranscript(
            string text, double durationSeconds, double? voicedRatio,
            double? noSpeechProbability, double? averageProbability, RobotConfig config)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (TranscriptJunkClassifier.IsJunk(text, durationSeconds, config) || IsRepetitiveLoop(text))
                return true;
            if (voicedRatio is double ratio && (!double.IsFinite(ratio) || ratio is < 0 or > 1)
                || noSpeechProbability is double noSpeech && (!double.IsFinite(noSpeech) || noSpeech is < 0 or > 1)
                || averageProbability is double probability && (!double.IsFinite(probability) || probability is < 0 or > 1))
                throw new InvalidDataException("Invalid Whisper confidence or voiced-ratio metric.");

            string normalized = string.Concat(text.Where(char.IsLetterOrDigit)).ToLowerInvariant();
            if (!KnownFillerPhrases.Contains(normalized)) return false;
            bool lowVoicedRatio = voicedRatio is double voiceRatio && voiceRatio < ClipAnalyzer.MinVoiceRatio;
            bool highNoSpeechProbability = noSpeechProbability is double noSpeechScore
                && noSpeechScore >= Math.Max(0.4, config.WhisperNoSpeechThreshold * 0.75);
            bool lowTextConfidence = averageProbability is double textProbability && textProbability < 0.4;
            return durationSeconds <= config.WhisperFillerMaxSeconds
                || lowVoicedRatio || highNoSpeechProbability || lowTextConfidence;
        }

        /// <summary>Detects the classic "the the the the" / repeated-sentence decoder loop.</summary>
        public static bool IsRepetitiveLoop(string text)
        {
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length < 12) return false;
            int distinct = words.Select(w => w.ToLowerInvariant().Trim('.', ',', '!', '?')).Distinct().Count();
            return distinct <= words.Length / 6;
        }

        private static float[] Load16kMono(string path)
        {
            using var reader = new AudioFileReader(path);
            ISampleProvider sp = reader;
            if (reader.WaveFormat.Channels > 1) sp = new StereoToMonoSampleProvider(sp);
            if (reader.WaveFormat.SampleRate != 16000) sp = new WdlResamplingSampleProvider(sp, 16000);
            var list = new List<float>();
            var buf = new float[16000];
            int n;
            while ((n = sp.Read(buf, 0, buf.Length)) > 0)
                for (int i = 0; i < n; i++) list.Add(buf[i]);
            return list.ToArray();
        }

        public void Dispose() => _factory?.Dispose();
    }
}
