using System.Globalization;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace RandySDR
{
    public sealed record SignalClues(bool NoiseOnly, double SignalSeconds, double? CtcssHz, int? SymbolRate,
        double TotalSeconds = 0)
    {
        public string Describe()
        {
            if (NoiseOnly) return "Noise only";
            var parts = new List<string>();
            if (SignalSeconds < 1 && SignalSeconds < TotalSeconds / 2)
                parts.Add("Brief signal " + SignalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            if (CtcssHz is double tone)
                parts.Add("CTCSS " + tone.ToString("0.0", CultureInfo.InvariantCulture) + " Hz");
            if (SymbolRate is int rate) parts.Add($"Digital ~{rate} baud");
            return string.Join(" | ", parts);
        }
    }

    /// <summary>Hints read from a recorded clip's demodulated audio; they do not identify or decode a signal.</summary>
    public static class SignalClueAnalyzer
    {
        private static readonly double[] CtcssTones =
        {
            67.0, 69.3, 71.9, 74.4, 77.0, 79.7, 82.5, 85.4, 88.5, 91.5, 94.8, 97.4, 100.0, 103.5, 107.2, 110.9,
            114.8, 118.8, 123.0, 127.3, 131.8, 136.5, 141.3, 146.2, 151.4, 156.7, 159.8, 162.2, 165.5, 167.9,
            171.3, 173.8, 177.3, 179.9, 183.5, 186.2, 189.9, 192.8, 196.6, 199.5, 203.5, 206.5, 210.7, 218.1,
            225.7, 229.1, 233.6, 241.8, 250.3, 254.1
        };

        public static SignalClues AnalyzeFile(string wavPath, string? mode)
        {
            using var reader = new AudioFileReader(wavPath);
            ISampleProvider provider = reader;
            if (reader.WaveFormat.Channels > 1)
                provider = new StereoToMonoSampleProvider(provider);
            int rate = provider.WaveFormat.SampleRate;
            var samples = new List<float>();
            var buffer = new float[rate];
            int count;
            while ((count = provider.Read(buffer, 0, buffer.Length)) > 0)
                samples.AddRange(buffer.AsSpan(0, count));
            return Analyze(samples.ToArray(), rate,
                string.Equals(mode, nameof(DemodulationMode.NarrowFm), StringComparison.OrdinalIgnoreCase));
        }

        public static SignalClues Analyze(float[] samples, int sampleRate, bool narrowFm)
        {
            if (sampleRate < 16000) return new SignalClues(false, samples.Length / (double)Math.Max(1, sampleRate), null, null);
            int frame = sampleRate / 10;
            var signal = new bool[samples.Length / frame];
            // Only narrow FM has a dependable no-carrier signature: loud, flat hiss.
            for (int i = 0; i < signal.Length; i++)
                signal[i] = !narrowFm || IsSignalFrame(samples.AsSpan(i * frame, frame), sampleRate);

            int longest = 0, run = 0;
            var runs = new List<(int Start, int Length)>();
            for (int i = 0; i <= signal.Length; i++)
            {
                if (i < signal.Length && signal[i]) { run++; continue; }
                longest = Math.Max(longest, run);
                if (run >= 3) runs.Add(((i - run) * frame, run * frame));
                run = 0;
            }
            double seconds = signal.Count(value => value) / 10.0;
            // A 200 ms burst can be a real packet, so only clips without one are called noise.
            if (narrowFm && signal.Length >= 10 && longest < 2)
                return new SignalClues(true, seconds, null, null);

            return new SignalClues(false, seconds,
                narrowFm ? DetectCtcss(samples, sampleRate, signal) : null,
                narrowFm ? DetectSymbolRate(samples, sampleRate, runs) : null,
                signal.Length / 10.0);
        }

        private static bool IsSignalFrame(ReadOnlySpan<float> frame, int sampleRate)
        {
            double mean = 0, energy = 0;
            foreach (float sample in frame) mean += sample;
            mean /= frame.Length;
            foreach (float sample in frame) energy += (sample - mean) * (sample - mean);
            // A carrier quiets the discriminator; open-squelch hiss sits near 0.64 RMS.
            if (Math.Sqrt(energy / frame.Length) < 0.5) return true;

            int size = 1;
            while (size * 2 <= frame.Length) size *= 2;
            double[] power = PowerSpectrum(frame[..size], size);
            return BandMean(power, sampleRate, 5000, 7000) > 0.6 * BandMean(power, sampleRate, 500, 2000);
        }

        private static double BandMean(double[] power, int sampleRate, double lowHz, double highHz)
        {
            double step = sampleRate / (double)((power.Length - 1) * 2), sum = 0;
            int low = (int)Math.Ceiling(lowHz / step), high = Math.Min(power.Length, (int)(highHz / step));
            for (int i = low; i < high; i++) sum += power[i];
            return sum / Math.Max(1, high - low);
        }

        // Hann-windowed, mean-removed power spectrum, zero-padded to fftSize (a power of two).
        private static double[] PowerSpectrum(ReadOnlySpan<float> samples, int fftSize)
        {
            double mean = 0;
            foreach (float sample in samples) mean += sample;
            mean /= samples.Length;
            var data = new Complex[fftSize];
            for (int i = 0; i < samples.Length; i++)
                data[i].X = (float)((samples[i] - mean) * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (samples.Length - 1))));
            FastFourierTransform.FFT(true, (int)Math.Log2(fftSize), data);
            var power = new double[fftSize / 2 + 1];
            for (int i = 0; i < power.Length; i++)
                power[i] = (double)data[i].X * data[i].X + (double)data[i].Y * data[i].Y;
            return power;
        }

        private static double? DetectCtcss(float[] samples, int sampleRate, bool[] signal)
        {
            // Two boxcar passes are enough anti-aliasing for a narrow sub-audible peak.
            int factor = sampleRate / 2000;
            float[] smoothed = Boxcar(Boxcar(samples, factor), factor);
            var low = new float[samples.Length / factor];
            for (int i = 0; i < low.Length; i++) low[i] = smoothed[i * factor];

            double lowRate = sampleRate / (double)factor;
            int block = (int)(2 * lowRate), blocks = 0, frame = sampleRate / 10;
            var votes = new Dictionary<double, int>();
            for (int start = 0; start + block <= low.Length && blocks < 15; start += block)
            {
                int first = start * factor / frame, end = Math.Min(signal.Length, (start + block) * factor / frame);
                int present = 0;
                for (int i = first; i < end; i++)
                    if (signal[i]) present++;
                if (end <= first || present < (end - first) * 0.8) continue;
                blocks++;

                double[] magnitude = PowerSpectrum(low.AsSpan(start, block), 8192).Select(Math.Sqrt).ToArray();
                double step = lowRate / 8192;
                int from = (int)(60 / step), to = (int)(260 / step), peak = from;
                for (int i = from; i < to; i++)
                    if (magnitude[i] > magnitude[peak]) peak = i;
                double median = magnitude[from..to].OrderBy(value => value).ElementAt((to - from) / 2);
                double tone = CtcssTones.MinBy(value => Math.Abs(value - peak * step));
                if (magnitude[peak] > 12 * median && Math.Abs(tone - peak * step) < 0.8)
                    votes[tone] = votes.GetValueOrDefault(tone) + 1;
            }
            if (votes.Count == 0) return null;
            var best = votes.MaxBy(vote => vote.Value);
            return best.Value >= 2 && best.Value >= blocks * 0.6 ? best.Key : null;
        }

        private static float[] Boxcar(float[] samples, int width)
        {
            var output = new float[samples.Length];
            double sum = 0;
            for (int i = 0; i < samples.Length; i++)
            {
                sum += samples[i];
                if (i >= width) sum -= samples[i - width];
                output[i] = (float)(sum / width);
            }
            return output;
        }

        /// <summary>
        /// Random data filtered around half its symbol rate and then squared has a spectral line at the symbol
        /// rate. Steady tones do the same, so a peaky spectrum in that band disqualifies the result.
        /// </summary>
        private static int? DetectSymbolRate(float[] samples, int sampleRate, List<(int Start, int Length)> runs)
        {
            int budget = sampleRate * 20;
            var segments = new List<float[]>();
            foreach (var (start, length) in runs)
            {
                if (budget < 4096) break;
                int take = Math.Min(length, budget);
                segments.Add(samples[start..(start + take)]);
                budget -= take;
            }

            double score4800 = SymbolLine(segments, sampleRate, 4800, maxPeakiness: 100);
            double score2400 = SymbolLine(segments, sampleRate, 2400, maxPeakiness: 15);
            bool has4800 = score4800 > 3, has2400 = score2400 > 4;
            if (has4800 && (!has2400 || score4800 >= score2400)) return 4800;
            return has2400 ? 2400 : null;
        }

        private static double SymbolLine(List<float[]> segments, int sampleRate, int rate, double maxPeakiness)
        {
            const int size = 4096;
            var line = new double[size / 2 + 1];
            var audio = new double[size / 2 + 1];
            int frames = 0;
            foreach (float[] segment in segments)
            {
                float[] squared = BandPassSquare(segment, sampleRate, 0.3 * rate, 0.7 * rate);
                for (int start = 0; start + size <= segment.Length; start += size / 2)
                {
                    double[] power = PowerSpectrum(squared.AsSpan(start, size), size);
                    double total = power.Sum() + 1e-20;
                    double[] raw = PowerSpectrum(segment.AsSpan(start, size), size);
                    for (int i = 0; i < line.Length; i++)
                    {
                        line[i] += power[i] / total;
                        audio[i] += raw[i];
                    }
                    frames++;
                }
            }
            if (frames < 6) return 0;

            double step = sampleRate / (double)size;
            double[] Band(double[] values, double low, double high) =>
                values[(int)Math.Ceiling(low / step)..((int)(high / step) + 1)];
            static double Median(double[] values) => values.OrderBy(value => value).ElementAt(values.Length / 2);

            double[] half = Band(audio, 0.3 * rate, 0.7 * rate);
            if (half.Max() > maxPeakiness * Median(half)) return 0;
            double floor = Median(Band(line, rate - 300, rate + 300));
            return floor > 0 ? Band(line, rate - 13, rate + 13).Max() / floor : 0;
        }

        private static float[] BandPassSquare(float[] samples, int sampleRate, double lowHz, double highHz)
        {
            int order = 1;
            while (1 << order < samples.Length) order++;
            var data = new Complex[1 << order];
            for (int i = 0; i < samples.Length; i++) data[i].X = samples[i];
            FastFourierTransform.FFT(true, order, data);
            double step = sampleRate / (double)data.Length;
            for (int i = 0; i < data.Length; i++)
            {
                double frequency = Math.Min(i, data.Length - i) * step;
                if (frequency < lowHz || frequency > highHz) data[i] = default;
            }
            FastFourierTransform.FFT(false, order, data);
            var output = new float[samples.Length];
            for (int i = 0; i < output.Length; i++) output[i] = data[i].X * data[i].X;
            return output;
        }
    }
}
