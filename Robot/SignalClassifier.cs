using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace RandySDR
{
    public sealed record SignalClassificationResult(
        SignalKind Kind, double Confidence, bool ShouldTranscribe,
        double VoicingRatio, double EnvelopePeriodicity, double SpectralFlatness);

    public static class SignalClassifier
    {
        /// <summary>Fixed score of the digital-voice heuristic; the default decoder gate must not exceed it.</summary>
        public const double DigitalVoiceConfidence = 0.55;
        private const int SampleRate = 16000;
        private const int FrameSize = SampleRate / 50;

        public static SignalClassificationResult ClassifyFile(string wavPath)
        {
            using var reader = new AudioFileReader(wavPath);
            ISampleProvider provider = reader;
            if (reader.WaveFormat.Channels > 1)
                provider = new StereoToMonoSampleProvider(provider);
            if (reader.WaveFormat.SampleRate != SampleRate)
                provider = new WdlResamplingSampleProvider(provider, SampleRate);

            var samples = new List<float>();
            var buffer = new float[SampleRate];
            int count;
            while ((count = provider.Read(buffer, 0, buffer.Length)) > 0)
                for (int i = 0; i < count; i++)
                    samples.Add(buffer[i]);
            return Classify(samples.ToArray(), SampleRate);
        }

        public static SignalClassificationResult Classify(float[] samples, int sampleRate)
        {
            ArgumentNullException.ThrowIfNull(samples);
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            if (samples.Any(sample => !float.IsFinite(sample)))
                throw new InvalidDataException("Audio contains a non-finite sample.");

            float[] normalized = RemoveDc(sampleRate == SampleRate ? samples : Resample(samples, sampleRate));
            int frames = normalized.Length / FrameSize;
            if (frames < 12)
                return Unknown();

            var rms = new double[frames];
            double totalEnergy = 0, maxRms = 0;
            for (int frame = 0; frame < frames; frame++)
            {
                double energy = 0;
                int start = frame * FrameSize;
                for (int i = start; i < start + FrameSize; i++)
                    energy += (double)normalized[i] * normalized[i];
                rms[frame] = Math.Sqrt(energy / FrameSize);
                totalEnergy += energy;
                maxRms = Math.Max(maxRms, rms[frame]);
            }

            double meanRms = Math.Sqrt(totalEnergy / (frames * FrameSize));
            if (meanRms < 0.0003)
                return Unknown();

            bool[] active = rms.Select(value => value >= Math.Max(0.0002, maxRms * 0.16)).ToArray();
            int firstActive = Array.FindIndex(active, value => value);
            int lastActive = Array.FindLastIndex(active, value => value);
            int trimStart = Math.Max(0, firstActive - 2) * FrameSize;
            int trimEnd = Math.Min(normalized.Length, (lastActive + 3) * FrameSize);
            if (trimStart > 0 || trimEnd < normalized.Length)
                return Classify(normalized[trimStart..trimEnd], SampleRate);

            double activeRatio = active.Count(value => value) / (double)frames;
            double envelopePeriodicity = MeasureEnvelopePeriodicity(active);
            var metrics = ClipAnalyzer.Analyze(normalized, SampleRate,
                new ClipAnalyzerOptions(0.25, 0.08, 0.03));
            double voicingRatio = MeasureVoicingRatio(normalized, active);
            double flatness = metrics.MeanFlatness;

            if (envelopePeriodicity >= 0.78 && activeRatio is >= 0.08 and <= 0.92
                && metrics.SpeechRatio < 0.12)
            {
                double confidence = Math.Clamp(0.82 + (envelopePeriodicity - 0.78) * 0.5
                    + (0.12 - metrics.SpeechRatio) * 0.5, 0, 0.98);
                return Result(SignalKind.DataBurst, confidence, voicingRatio, envelopePeriodicity, flatness);
            }

            double envelopeVariation = MeasureVariation(rms, meanRms);
            if (IsMostlyInterference(normalized))
                return Result(SignalKind.CarrierSpur, 0.9, voicingRatio, envelopePeriodicity, flatness);
            if (metrics.ToneRatio >= 0.65 && activeRatio >= 0.9
                || envelopeVariation < 0.04 && flatness < 0.12 && metrics.SpeechRatio < 0.05 && activeRatio >= 0.9)
            {
                double confidence = Math.Clamp(0.82 + Math.Max(0, metrics.ToneRatio - 0.65) * 0.4
                    + Math.Max(0, 0.04 - envelopeVariation), 0, 0.98);
                return Result(SignalKind.CarrierSpur, confidence, voicingRatio, envelopePeriodicity, flatness);
            }

            if (metrics.SpeechSec >= 0.25 && metrics.SpeechRatio >= 0.08)
            {
                double confidence = Math.Clamp(0.62 + Math.Min(0.2, metrics.SpeechRatio * 0.35)
                    + Math.Min(0.15, voicingRatio * 0.15), 0, 0.97);
                return Result(SignalKind.AnalogVoice, confidence, voicingRatio, envelopePeriodicity, flatness);
            }

            if (activeRatio >= 0.15 && envelopePeriodicity < 0.65
                && (metrics.SpeechRatio >= 0.03 || voicingRatio >= 0.12) && flatness >= 0.08)
                return Result(SignalKind.DigitalVoice, DigitalVoiceConfidence, voicingRatio, envelopePeriodicity, flatness);

            return Unknown(voicingRatio, envelopePeriodicity, flatness);
        }

        private static SignalClassificationResult Result(
            SignalKind kind, double confidence, double voicingRatio, double envelopePeriodicity, double flatness) =>
            new(kind, confidence, kind is not (SignalKind.DigitalVoice or SignalKind.DataBurst or SignalKind.CarrierSpur),
                voicingRatio, envelopePeriodicity, flatness);

        private static SignalClassificationResult Unknown(
            double voicingRatio = 0, double envelopePeriodicity = 0, double flatness = 0) =>
            new(SignalKind.Unknown, 0, true, voicingRatio, envelopePeriodicity, flatness);

        private static bool IsMostlyInterference(float[] samples)
        {
            const int window = SampleRate * 2;
            int windows = samples.Length / window, junk = 0;
            for (int i = 0; i < windows; i++)
                if (SignalScreen.Classify(samples[(i * window)..((i + 1) * window)], SampleRate)
                    is ClipClass.Interference or ClipClass.Tone)
                    junk++;
            return windows > 0 && junk >= windows * 0.8;
        }

        private static double MeasureEnvelopePeriodicity(bool[] active)
        {
            double best = 0;
            int maxLag = Math.Min(30, active.Length / 3);
            for (int lag = 2; lag <= maxLag; lag++)
            {
                double meanA = 0, meanB = 0;
                int count = active.Length - lag;
                for (int i = 0; i < count; i++)
                {
                    if (active[i]) meanA++;
                    if (active[i + lag]) meanB++;
                }
                meanA /= count;
                meanB /= count;
                double covariance = 0, varianceA = 0, varianceB = 0;
                for (int i = 0; i < count; i++)
                {
                    double a = (active[i] ? 1 : 0) - meanA;
                    double b = (active[i + lag] ? 1 : 0) - meanB;
                    covariance += a * b;
                    varianceA += a * a;
                    varianceB += b * b;
                }
                if (varianceA > 0 && varianceB > 0)
                    best = Math.Max(best, covariance / Math.Sqrt(varianceA * varianceB));
            }
            return best;
        }

        private static double MeasureVoicingRatio(float[] samples, bool[] active)
        {
            int examined = 0, voiced = 0;
            for (int frame = 0; frame < active.Length; frame += 3)
            {
                if (!active[frame]) continue;
                examined++;
                int start = frame * FrameSize;
                int step = 4;
                int count = FrameSize / step;
                double best = 0;
                for (int lag = 10; lag <= 50; lag++)
                {
                    double cross = 0, left = 0, right = 0;
                    for (int i = lag; i < count; i++)
                    {
                        double a = samples[start + i * step];
                        double b = samples[start + (i - lag) * step];
                        cross += a * b;
                        left += a * a;
                        right += b * b;
                    }
                    if (left > 0 && right > 0)
                        best = Math.Max(best, cross / Math.Sqrt(left * right));
                }
                if (best >= 0.62) voiced++;
            }
            return examined == 0 ? 0 : voiced / (double)examined;
        }

        private static double MeasureVariation(double[] values, double mean)
        {
            double sum = 0;
            foreach (double value in values)
            {
                double difference = value - mean;
                sum += difference * difference;
            }
            return mean == 0 ? 0 : Math.Sqrt(sum / values.Length) / mean;
        }

        // FM audio from an off-frequency lock carries a large DC offset that hides speech from the heuristics.
        private static float[] RemoveDc(float[] samples)
        {
            var output = new float[samples.Length];
            float pole = (float)Math.Exp(-2 * Math.PI * 80 / SampleRate);
            float previous = samples.Length > 0 ? samples[0] : 0, y = 0;
            for (int i = 0; i < samples.Length; i++)
            {
                y = pole * (y + samples[i] - previous);
                previous = samples[i];
                output[i] = y;
            }
            return output;
        }

        private static float[] Resample(float[] samples, int sampleRate)
        {
            int outputLength = (int)Math.Round(samples.Length * (SampleRate / (double)sampleRate));
            var output = new float[outputLength];
            for (int i = 0; i < output.Length; i++)
            {
                double position = i * (sampleRate / (double)SampleRate);
                int left = (int)position;
                int right = Math.Min(left + 1, samples.Length - 1);
                double fraction = position - left;
                output[i] = (float)(samples[left] * (1 - fraction) + samples[right] * fraction);
            }
            return output;
        }
    }
}
