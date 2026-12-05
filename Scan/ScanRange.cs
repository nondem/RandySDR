namespace RandySDR
{
    public sealed record ScanRange(string? PresetName, double StartMHz, double StopMHz, double StepKHz, bool UseCbChannels);
}
