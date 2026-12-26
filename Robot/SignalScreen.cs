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
            if (crossings / (double)(frames * frameSize) > 0.35) return ClipClass.Noise;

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
            return ClipClass.Uncertain;
        }
    }
}
