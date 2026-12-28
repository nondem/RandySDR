using System.Text.Json;

namespace RandySDR
{
    internal sealed class DashboardLayoutStore
    {
        private readonly string _path;
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
        internal const int MinimumDistance = 260;
        internal const int DefaultDistance = 280;
        internal const int MaximumDistance = 400;

        internal static int ClampDistance(int distance) => distance == 0 ? 0
            : Math.Clamp(distance, MinimumDistance, MaximumDistance);

        internal DashboardLayoutStore(string directory) => _path = Path.Combine(directory, "dashboard-layout.json");
        internal bool Exists => File.Exists(_path);

        internal DashboardLayout Load()
        {
            string json = File.ReadAllText(_path);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("Version", out var version) ||
                version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out int versionNumber))
                throw new JsonException("The layout version is invalid.");
            if (versionNumber == 1)
                return new DashboardLayout();
            var layout = JsonSerializer.Deserialize<DashboardLayout>(json, Options)
                ?? throw new JsonException("The layout is empty.");
            if (layout.Version != 2)
                throw new JsonException("The layout version is unsupported.");
            layout.ScanSplitterDistance = ClampDistance(layout.ScanSplitterDistance);
            layout.ManualSplitterDistance = ClampDistance(layout.ManualSplitterDistance);
            return layout;
        }

        internal void Save(DashboardLayout layout)
        {
            layout.ScanSplitterDistance = ClampDistance(layout.ScanSplitterDistance);
            layout.ManualSplitterDistance = ClampDistance(layout.ManualSplitterDistance);
            string directory = Path.GetDirectoryName(_path)!;
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, $".dashboard-layout-{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(layout, Options));
                File.Move(temporary, _path, true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    internal sealed class DashboardLayout
    {
        public int Version { get; set; } = 2;
        public int ScanSplitterDistance { get; set; }
        public int ManualSplitterDistance { get; set; }
        public string[] HiddenRecentClipColumns { get; set; } = Array.Empty<string>();
    }
}
