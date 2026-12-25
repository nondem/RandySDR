namespace RandySDR
{
    public sealed class FrequencyTuneEventArgs(long frequencyHz, bool exact) : EventArgs
    {
        public long FrequencyHz { get; } = frequencyHz;
        public bool Exact { get; } = exact;
    }
}
