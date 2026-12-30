// RobotConfig - persisted settings for the scan-automation features (%AppData%\RandySDR\robot-config.json).
using System.Text.Json;

namespace RandySDR
{
    public enum AutoLockoutMode { Off, SuggestOnly, Auto }

    public sealed class RobotConfig
    {
        // Every feature is opt-in.
        public bool RecordClips { get; set; }
        public bool Transcribe { get; set; }
        public bool Classify { get; set; }
        public bool AnalyzeClips { get; set; }
        public double PreRollSeconds { get; set; } = 1;
        public double ConfirmationSeconds { get; set; } = 0.25;
        public double HangSeconds { get; set; } = 1;
        public AutoLockoutMode LockoutMode { get; set; } = AutoLockoutMode.SuggestOnly;
        /// <summary>Resume scanning early when a locked channel carries no audio for EarlySkipSeconds (requires an active squelch).</summary>
        public bool EarlySkip { get; set; }
        public double EarlySkipSeconds { get; set; } = 4;
        public bool SpeechEarlySkip { get; set; }
        public double SpeechEarlySkipSeconds { get; set; } = 10;
        public double ScreenerSeconds { get; set; } = 4;
        /// <summary>ScreenerBot leaves a channel after this long without identifiable speech; 0 disables.</summary>
        public double NoSpeechReleaseSeconds { get; set; } = 30;
        /// <summary>ScreenerBot takes a break from a channel held this long, even with speech; 0 disables.</summary>
        public double MaxDwellSeconds { get; set; } = 180;
        public double TriageMinSpeechSeconds { get; set; } = 1.0;
        public double TriageMinSpeechRatio { get; set; } = 0.20;
        public double TriageMaxCarrierRatio { get; set; } = 0.05;

        public string ClipFolder { get; set; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "RandySDR", "Clips");
        public int VoiceRetentionDays { get; set; } = 30;
        public int CarrierRetentionDays { get; set; } = 3;
        public int MaxClipSeconds { get; set; } = 120;
        public double MinFreeGb { get; set; } = 5;

        public string WhisperModel { get; set; } = "LargeV3Turbo";
        public string WhisperLanguage { get; set; } = "en";
        public string OllamaUrl { get; set; } = "http://localhost:11434";
        public string OllamaModel { get; set; } = "qwen3.5:35b-a3b-q4_K_M";
        public double OllamaTemperature { get; set; } = 0;
        public int OllamaContextTokens { get; set; } = 4096;
        public int OllamaTimeoutSeconds { get; set; } = 90;
        public string OllamaKeepAlive { get; set; } = "5m";
        public bool OllamaThink { get; set; }
        /// <summary>Extra guidance appended to the classification prompt (e.g. local agencies, jargon).</summary>
        public string OllamaExtraPrompt { get; set; } = "";

        public double WhisperNoSpeechThreshold { get; set; } = 0.6;
        public int WhisperThreads { get; set; }
        /// <summary>Optional vocabulary hint passed to Whisper (call signs, place names, 10-codes).</summary>
        public string WhisperPrompt { get; set; } = "";
        public string[] WhisperShortClipFillerPhrases { get; set; } =
            new[] { "thank you", "thanks for watching", "thank you for watching", "subscribe",
                "please like", "subtitles by", "amara org", "www" };
        public double WhisperFillerMaxSeconds { get; set; } = 4;
        public string DigitalDecoderExecutablePath { get; set; } = "";
        public string DsdFmeExecutablePath { get; set; } = "";
        public string MultimonNgExecutablePath { get; set; } = "";
        public SidecarProfile SidecarProfile { get; set; } = global::RandySDR.SidecarProfile.Custom;
        /// <summary>Default route arguments; DSD-FME also supports the {sampleRate} and {voicePath} tokens.</summary>
        public string DigitalDecoderArguments { get; set; } = "{clipPath}";
        public int DigitalDecoderTimeoutSeconds { get; set; } = 30;
        public double DigitalDecoderMinConfidence { get; set; } = SignalClassifier.DigitalVoiceConfidence;

        public static string? ValidateDigitalDecoderSettings(
            string executablePath, SidecarProfile profile, string arguments, int timeoutSeconds)
        {
            if (string.IsNullOrWhiteSpace(executablePath)) return null;
            if (!Enum.IsDefined(profile)) return "Choose a supported decoder profile.";
            if (!File.Exists(executablePath.Trim())) return "The configured digital decoder executable does not exist.";
            if (timeoutSeconds is < 1 or > 600) return "Digital decoder timeout must be between 1 and 600 seconds.";
            if (string.IsNullOrWhiteSpace(arguments))
                return "Decoder arguments must include the {clipPath} token.";
            IReadOnlyList<string> tokens;
            try { tokens = SidecarDecoderClient.TokenizeArguments(arguments); }
            catch (FormatException) { return "Decoder argument template has an unmatched quote."; }
            if (!tokens.Any(token => token.Contains("{clipPath}", StringComparison.Ordinal)))
                return "Decoder arguments must include the {clipPath} token.";
            return null;
        }

        public static string DataDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RandySDR");
        private static string FilePath => Path.Combine(DataDirectory, "robot-config.json");

        public static RobotConfig Load()
        {
            try
            {
                if (File.Exists(FilePath))
                    return JsonSerializer.Deserialize<RobotConfig>(File.ReadAllText(FilePath)) ?? new RobotConfig();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Could not load robot config: {ex.Message}");
            }
            return new RobotConfig();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Could not save robot config: {ex.Message}");
            }
        }
    }
}
