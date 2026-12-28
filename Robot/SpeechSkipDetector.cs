namespace RandySDR
{
    /// <summary>Conservative, per-lock speech screening; uncertain audio disables skipping for the lock.</summary>
    public sealed class SpeechSkipDetector
    {
        private readonly int _sampleRate;
        private readonly float[] _window;
        private int _filled;
        private long _screenedSamples;
        private bool _speechOrUncertain;

        public SpeechSkipDetector(int sampleRate)
        {
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            _sampleRate = sampleRate;
            _window = new float[sampleRate * 2];
        }

        public static double MeasureVoicedRatio(float[] samples, int sampleRate)
        {
            ArgumentNullException.ThrowIfNull(samples);
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            if (samples.Any(sample => !float.IsFinite(sample)))
                throw new InvalidDataException("Audio contains a non-finite sample.");
            return ClipAnalyzer.Analyze(samples, sampleRate).SpeechRatio;
        }

        public void Add(float[] samples)
        {
            int offset = 0;
            while (offset < samples.Length)
            {
                int count = Math.Min(_window.Length - _filled, samples.Length - offset);
                Array.Copy(samples, offset, _window, _filled, count);
                _filled += count;
                offset += count;
                if (_filled != _window.Length) continue;
                var classification = SignalScreen.Classify(_window, _sampleRate);
                if (classification is ClipClass.Voice or ClipClass.Uncertain)
                    _speechOrUncertain = true;
                _screenedSamples += _window.Length;
                _filled = 0;
            }
        }

        public bool ShouldSkip(double seconds)
        {
            if (_speechOrUncertain || _screenedSamples < Math.Max(6, seconds) * _sampleRate) return false;
            if (_filled == 0) return true;
            if (_filled < _sampleRate / 4) return false;
            var partial = SignalScreen.Classify(_window[.._filled], _sampleRate);
            if (partial is ClipClass.Voice or ClipClass.Uncertain)
            {
                _speechOrUncertain = true;
                return false;
            }
            return true;
        }
    }
}
