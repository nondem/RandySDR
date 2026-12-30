using NAudio.Dsp;

namespace RandySDR
{
    // Conservative audio-only evidence: anything varying or not clearly noise/tone stays uncertain.
    internal static class SignalScreen
    {
        public static ClipClass Classify(float[] samples, int sampleRate)
        {
            int frameSize = Math.Max(1, sampleRate / 50);
            int frames = samples.Length / frameSize;
            if (frames < 10) return ClipClass.Uncertain;
            double sum = 0, sumSquared = 0;
            long crossings = 0;
            for (int f = 0; f < frames; f++)
            {
                double frameEnergy = 0;
                int start = f * frameSize;
                for (int i = start; i < start + frameSize; i++)
                {
                    double sample = samples[i];
                    if (!double.IsFinite(sample)) return ClipClass.Uncertain;
                    frameEnergy += sample * sample;
                    if (i > start && (samples[i] >= 0) != (samples[i - 1] >= 0)) crossings++;
                }
                double rms = Math.Sqrt(frameEnergy / frameSize);
                sum += rms;
                sumSquared += rms * rms;
            }
            double mean = sum / frames;
            if (mean == 0) return ClipClass.Carrier;
            double variation = Math.Sqrt(Math.Max(0, sumSquared / frames - mean * mean)) / mean;
            if (variation > 0.15) return ClipClass.Uncertain;
            if (crossings / (double)(frames * frameSize) > 0.35)
                return ClassifySpectrum(samples, sampleRate) == ClipClass.Interference
                    ? ClipClass.Interference : ClipClass.Noise;

            int length = Math.Min(samples.Length, sampleRate / 10);
            int maxLag = Math.Min(sampleRate / 250, length / 4);
            int minLag = Math.Max(1, sampleRate / 4000);
            for (int lag = minLag; lag <= maxLag; lag++)
            {
                double cross = 0, left = 0, right = 0;
                for (int i = lag; i < length; i++)
                {
                    double a = samples[i], b = samples[i - lag];
                    cross += a * b;
                    left += a * a;
                    right += b * b;
                }
                if (left > 0 && right > 0 && cross / Math.Sqrt(left * right) > 0.97)
                    return ClipClass.Tone;
            }
            return ClassifySpectrum(samples, sampleRate);
        }

        /// <summary>
        /// Constant-level audio only. 4FSK voice/data (DMR, P25, NXDN, YSF) keeps its energy below
        /// 3.5 kHz and changes spectrum every frame, so it stays Uncertain. Buzzes and birdies are
        /// either dominated by high audio frequencies or barely change.
        /// </summary>
        private static ClipClass ClassifySpectrum(float[] samples, int sampleRate)
        {
            int order = (int)Math.Log2(Math.Max(64, sampleRate / 40));
            int size = 1 << order;
            int low = (int)Math.Ceiling(80.0 * size / sampleRate);
            int split = (int)(3500.0 * size / sampleRate);
            int top = Math.Min(size / 2, (int)(8000.0 * size / sampleRate));
            if (samples.Length < size * 2 || top <= split) return ClipClass.Uncertain;

            var buffer = new Complex[size];
            var shape = new double[top - low];
            var previous = new double[top - low];
            var average = new double[top - low];
            double highEnergy = 0, totalEnergy = 0, change = 0;
            int frames = 0, changes = 0;
            for (int start = 0; start + size <= samples.Length; start += size)
            {
                for (int i = 0; i < size; i++)
                {
                    buffer[i].X = samples[start + i] * (float)FastFourierTransform.HannWindow(i, size);
                    buffer[i].Y = 0;
                }
                FastFourierTransform.FFT(true, order, buffer);
                double frameEnergy = 0;
                for (int bin = low; bin < top; bin++)
                {
                    double power = (double)buffer[bin].X * buffer[bin].X + (double)buffer[bin].Y * buffer[bin].Y;
                    shape[bin - low] = power;
                    frameEnergy += power;
                    if (bin >= split) highEnergy += power;
                }
                if (frameEnergy <= 0) continue;
                totalEnergy += frameEnergy;
                double difference = 0;
                for (int i = 0; i < shape.Length; i++)
                {
                    shape[i] /= frameEnergy;
                    average[i] += shape[i];
                    difference += Math.Abs(shape[i] - previous[i]);
                }
                if (frames++ > 0) { change += difference / 2; changes++; }
                (shape, previous) = (previous, shape);
            }
            if (changes == 0) return ClipClass.Uncertain;

            double high = highEnergy / totalEnergy;
            double flux = change / changes;
            double peak = average.OrderByDescending(value => value).Take(3).Sum() / frames;
            if (flux < 0.3 || high > 0.45 && (flux < 0.46 || peak > 0.2)) return ClipClass.Interference;
            // Open-squelch static is flat and reaches well above the digital voice band.
            return high > 0.25 && (peak < 0.08 || flux > 0.45 && peak < 0.15) ? ClipClass.Noise : ClipClass.Uncertain;
        }
    }
}
