using System.Text.RegularExpressions;

namespace RandySDR
{
    public static class TranscriptJunkClassifier
    {
        private static readonly Regex Captions = new(
            @"^(?:\s*(?:\*[^*\r\n]{1,120}\*|\[[^\[\]\r\n]{1,120}\]|\([^()\r\n]{1,120}\))[\s.,!?;:\-]*)+$",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        private static readonly Regex Words = new(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant);

        public static bool IsJunk(string text, double durationSeconds, RobotConfig config)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (!double.IsFinite(durationSeconds) || durationSeconds < 0 ||
                !double.IsFinite(config.WhisperFillerMaxSeconds) || config.WhisperFillerMaxSeconds < 0 ||
                config.WhisperShortClipFillerPhrases == null)
                throw new InvalidDataException("Invalid Whisper filler settings or clip duration.");
            if (Captions.IsMatch(text)) return true;
            if (durationSeconds > config.WhisperFillerMaxSeconds) return false;
            var words = Tokens(text);
            if (words.Length == 0) return false;
            var phrases = config.WhisperShortClipFillerPhrases
                .Where(phrase => !string.IsNullOrWhiteSpace(phrase)).Select(Tokens)
                .Where(phrase => phrase.Length > 0).ToArray();
            var matches = new bool[words.Length + 1];
            matches[0] = true;
            for (int i = 0; i < words.Length; i++)
                if (matches[i])
                    foreach (var phrase in phrases)
                        if (i + phrase.Length <= words.Length &&
                            phrase.SequenceEqual(words.Skip(i).Take(phrase.Length)))
                            matches[i + phrase.Length] = true;
            return matches[words.Length];
        }

        private static string[] Tokens(string text) => Words.Matches(text)
            .Select(match => match.Value.ToLowerInvariant()).ToArray();
    }
}
