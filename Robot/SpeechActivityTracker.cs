namespace RandySDR
{
    /// <summary>Per-lock count of how long the channel has gone without evidence of speech.</summary>
    public sealed class SpeechActivityTracker
    {
        private readonly int _sampleRate;
        private readonly float[] _window;
        private int _filled;
        private long _silentSamples;

        public SpeechActivityTracker(int sampleRate)
        {
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            _sampleRate = sampleRate;
            _window = new float[sampleRate * 2];
        }

        public bool HeardSpeech { get; private set; }
        public double SecondsWithoutSpeech => _silentSamples / (double)_sampleRate;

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
                _filled = 0;
                if (SpeechEvidence.IsSpeech(_window, _sampleRate))
                {
                    HeardSpeech = true;
                    _silentSamples = 0;
                }
                else _silentSamples += _window.Length;
            }
        }
    }
}
