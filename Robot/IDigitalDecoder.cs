namespace RandySDR
{
    public enum SidecarProfile { Custom, DsdFme, MultimonNg }
    public enum DigitalProtocol { DMR, P25, NXDN, YSF, POCSAG, FLEX, AFSK, DTMF, Unknown }
    public enum DigitalDecodeFailure { NotConfigured, TimedOut, UnsupportedInput }
    public enum DigitalDecodeQuality { Decoded, PartialSync, NoDecode }

    public sealed record DigitalDecodeResult(
        DigitalProtocol Protocol, string? ColorCodeOrNac, int? Slot,
        string? TalkgroupOrId, bool IsEncrypted, string Summary, DigitalDecodeQuality? Quality = null)
    {
        /// <summary>Temporary WAV of clear decoded voice; the receiver of the result deletes it.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? VoiceWavPath { get; init; }
    }

    public sealed record DigitalDecodeContext(long ClipId, SignalKind? ClassifierSignalKind,
        double? SignalClassifierConfidence, double? ClipDurationSeconds);

    public sealed record SidecarRoute(SidecarProfile Profile, bool IsFallback, string ExecutablePath, IReadOnlyList<string> Arguments);

    public sealed class SidecarDiagnostic
    {
        public string CorrelationId { get; set; } = Guid.NewGuid().ToString("N");
        public long? ClipId { get; set; }
        public SignalKind? SignalKind { get; set; }
        public SignalKind? ClassifierSignalKind { get; set; }
        public double? SignalClassifierConfidence { get; set; }
        public double? ClipDurationSeconds { get; set; }
        public string Route { get; set; } = "NotConfigured";
        public SidecarProfile? Profile { get; set; }
        public string? ExecutablePath { get; set; }
        public string? InputPath { get; set; }
        public string[] Arguments { get; set; } = Array.Empty<string>();
        public bool ProcessStarted { get; set; }
        public int? InputSampleRate { get; set; }
        public int? InputChannels { get; set; }
        public double? InputDurationSeconds { get; set; }
        public bool TemporaryWavCreated { get; set; }
        public int? TemporarySampleRate { get; set; }
        public int? TemporaryChannels { get; set; }
        public double? TemporaryDurationSeconds { get; set; }
        public int? ExitCode { get; set; }
        public long ElapsedMilliseconds { get; set; }
        public bool TimedOut { get; set; }
        public bool KillAttempted { get; set; }
        public bool? KillSucceeded { get; set; }
        public string Outcome { get; set; } = "Started";
        public string? Reason { get; set; }
        public DigitalProtocol? Protocol { get; set; }
        public bool? IsEncrypted { get; set; }
        public bool? StdoutEmpty { get; set; }
        public string StdoutTail { get; set; } = "";
        public string StderrTail { get; set; } = "";
    }

    public sealed class DigitalDecoderException : Exception
    {
        public DigitalDecodeFailure Failure { get; }

        public DigitalDecoderException(DigitalDecodeFailure failure, string message, Exception? innerException = null)
            : base(message, innerException) => Failure = failure;
    }

    public interface IDigitalDecoder
    {
        bool IsEnabled { get; }
        bool CanDecode(SignalKind signalKind) => IsEnabled;
        Task<DigitalDecodeResult?> DecodeAsync(string wavPath, CancellationToken cancellationToken);
        Task<DigitalDecodeResult?> DecodeAsync(string wavPath, SignalKind signalKind, CancellationToken cancellationToken) =>
            DecodeAsync(wavPath, cancellationToken);
        Task<DigitalDecodeResult?> DecodeAsync(string wavPath, SignalKind signalKind, long clipId, CancellationToken cancellationToken) =>
            DecodeAsync(wavPath, signalKind, cancellationToken);
        Task<DigitalDecodeResult?> DecodeAsync(string wavPath, SignalKind signalKind, DigitalDecodeContext context, CancellationToken cancellationToken) =>
            DecodeAsync(wavPath, signalKind, context.ClipId, cancellationToken);
    }
}
