namespace RandySDR
{
    /// <summary>US Eastern (EST/EDT) time for logs, file names and UI. Storage and timers stay in UTC.</summary>
    public static class AppTime
    {
        private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

        public static DateTimeOffset Now => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Eastern);

        /// <summary>Converts to Eastern. A value with unspecified kind is treated as UTC.</summary>
        public static DateTimeOffset ToEastern(DateTime time)
        {
            DateTime utc = time.Kind == DateTimeKind.Local
                ? time.ToUniversalTime()
                : DateTime.SpecifyKind(time, DateTimeKind.Utc);
            return TimeZoneInfo.ConvertTime(new DateTimeOffset(utc), Eastern);
        }

        public static string LogStamp(DateTime time) =>
            ToEastern(time).ToString("yyyy-MM-dd HH:mm:ss.fff zzz", System.Globalization.CultureInfo.InvariantCulture);
    }
}
