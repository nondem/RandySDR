namespace RandySDR
{
    /// <summary>
    /// Positive proof of speech: a pitch that moves while the loudness changes, with real energy in the
    /// voice band. Static has no pitch, carriers and buzzes hold a steady pitch or level, and wandering DC
    /// or rumble has almost nothing between 300 and 3000 Hz. A miss does not prove there is no signal.
    /// </summary>
    public static class SpeechEvidence
    {
        private const int AnalysisRate = 16_000;
        private const int FrameLength = AnalysisRate / 25;
        private const int MinLag = AnalysisRate / 400;
        private const int MaxLag = AnalysisRate / 75;
        private const double MinCorrelation = 0.5;
        private const double MinMovingPitchRatio = 0.08;
        private const double MinLevelVariation = 0.10;
        private const double MinVoiceBandShare = 0.15;
        private const int FirstVoiceBin = 300 * FrameLength / AnalysisRate;
        private const int LastVoiceBin = 3000 * FrameLength / AnalysisRate;
        private static readonly double[] Cosine = Enumerable.Range(0, FrameLength)
            .Select(i => Math.Cos(2 * Math.PI * i / FrameLength)).ToArray();
        private static readonly double[] Sine = Enumerable.Range(0, FrameLength)
            .Select(i => Math.Sin(2 * Math.PI * i / FrameLength)).ToArray();

        public static bool IsSpeech(ReadOnlySpan<float> samples, int sampleRate)
        {
            int step = Math.Max(1, sampleRate / AnalysisRate);
            var audio = new double[samples.Length / step];
            for (int i = 0; i < audio.Length; i++)
            {
                for (int j = 0; j < step; j++) audio[i] += samples[i * step + j];
                audio[i] /= step;
            }
            int frames = audio.Length / FrameLength;
            if (frames < 2) return false;

            var levels = new double[frames];
            var frame = new double[FrameLength];
            var correlation = new double[MaxLag];
            int moving = 0, previousLag = 0, previousFrame = 0;
            double totalEnergy = 0, voiceEnergy = 0;
            for (int f = 0; f < frames; f++)
            {
                double mean = 0;
                for (int i = 0; i < FrameLength; i++) mean += audio[f * FrameLength + i];
                mean /= FrameLength;
                double energy = 0;
                for (int i = 0; i < FrameLength; i++)
                {
                    frame[i] = audio[f * FrameLength + i] - mean;
                    energy += frame[i] * frame[i];
                }
                levels[f] = Math.Sqrt(energy / FrameLength);
                if (energy <= 1e-12) continue;
                totalEnergy += energy;
                voiceEnergy += VoiceBandEnergy(frame);

                int lag = 0;
                double best = MinCorrelation;
                for (int k = MinLag; k < MaxLag; k++)
                {
                    double sum = 0;
                    for (int i = k; i < FrameLength; i++) sum += frame[i] * frame[i - k];
                    correlation[k] = sum / energy * FrameLength / (FrameLength - k);
                    if (correlation[k] > best) { best = correlation[k]; lag = k; }
                }
                if (lag == 0) continue;
                if (previousLag != 0 && f - previousFrame <= 2)
                {
                    double change = Math.Abs(lag - previousLag) / (double)previousLag;
                    if (change > 0.01 && change < 0.2) moving++;
                }
                previousLag = lag;
                previousFrame = f;
            }

            double average = levels.Average();
            if (average <= 0) return false;
            double variation = Math.Sqrt(levels.Average(level => (level - average) * (level - average))) / average;
            return variation >= MinLevelVariation && moving >= MinMovingPitchRatio * frames
                && voiceEnergy >= MinVoiceBandShare * totalEnergy;
        }

        private static double VoiceBandEnergy(double[] frame)
        {
            double sum = 0;
            for (int bin = FirstVoiceBin; bin < LastVoiceBin; bin++)
            {
                double real = 0, imaginary = 0;
                for (int i = 0, phase = 0; i < FrameLength; i++, phase = (phase + bin) % FrameLength)
                {
                    real += frame[i] * Cosine[phase];
                    imaginary += frame[i] * Sine[phase];
                }
                sum += real * real + imaginary * imaginary;
            }
            return 2 * sum / FrameLength;
        }
    }
}
