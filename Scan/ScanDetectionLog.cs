using System.Globalization;
using System.Text;

namespace RandySDR
{
    public sealed record ScanDetectionLogEntry(DateTimeOffset Time, double MHz, double Db, string Mode, string Channel);

    public sealed class ScanDetectionLog : IDisposable
    {
        public const int MaxRecentEntries = 500;

        private readonly string _filePath;
        private StreamWriter? _writer;

        public long Count { get; private set; }
        public string FilePath => _filePath;

        public ScanDetectionLog(string directory)
        {
            string fileName = $"scan-log-{AppTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.csv";
            _filePath = Path.Combine(directory, fileName);
        }

        public void Append(ScanDetectionLogEntry entry)
        {
            EnsureWriter();

            _writer!.WriteLine(string.Join(",",
                Csv(entry.Time.ToString("O", CultureInfo.InvariantCulture)),
                entry.MHz.ToString("0.0000", CultureInfo.InvariantCulture),
                entry.Db.ToString("F1", CultureInfo.InvariantCulture),
                Csv(entry.Mode),
                Csv(entry.Channel)));
            _writer.Flush();
            ((FileStream)_writer.BaseStream).Flush(true);

            Count++;
        }

        public void ExportTo(string path)
        {
            if (Count == 0)
                throw new InvalidOperationException("The detection log is empty.");

            _writer?.Flush();
            if (_writer != null)
                ((FileStream)_writer.BaseStream).Flush(true);
            File.Copy(_filePath, path, overwrite: true);
        }

        private void EnsureWriter()
        {
            if (_writer != null) return;

            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var file = new FileStream(_filePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            try
            {
                var writer = new StreamWriter(file, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                writer.WriteLine("Time,MHz,dB above floor,Mode,Channel");
                writer.Flush();
                file.Flush(true);
                _writer = writer;
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        private static string Csv(string value) =>
            "\"" + value.Replace("\"", "\"\"") + "\"";

        public void Dispose()
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
