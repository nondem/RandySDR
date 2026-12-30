using System.Reflection;
using System.Text.Json;
using RandySDR;

internal static class PresetLayoutChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static void Run()
    {
        string directory = Path.Combine(Path.GetTempPath(), "RandySDR-presets-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "dashboard-layout.json"),
                "{\"Version\":1,\"Panels\":[{\"Id\":\"radio\",\"X\":400}]}");
            int scanDistance;
            int manualDistance;
            using (var form = CreateForm(directory))
            {
                var splitter = Field<SplitContainer>(form, "_workspace");
                var scan = Field<Panel>(form, "_scanRegion");
                var manual = Field<Panel>(form, "_manualRegion");
                var tape = form.Controls.Find("frequencyTape", true).Single();
                var spectrumToggle = Field<CheckBox>(form, "chkSpectrumEnabled");
                var resultsToggle = Field<CheckBox>(form, "_showScanResults");
                CheckUpperViewport(form);
                Check(scan.Visible && !manual.Visible && !tape.Visible, "Scan should be the initial preset.");
                Check(form.Controls.Find("scanResults", true).Single().Visible, "Scan results should be visible.");
                var scanGrid = Field<TableLayoutPanel>(form, "_scanGrid");
                var robotViewport = Field<CardGroupBox>(form, "_cardRobot").Parent!;
                var resultsControl = (TabControl)form.Controls.Find("scanResults", true).Single();
                Check(scanGrid.GetPositionFromControl(robotViewport) == new TableLayoutPanelCellPosition(1, 0)
                    && scanGrid.GetPositionFromControl(resultsControl) == new TableLayoutPanelCellPosition(1, 1)
                    && resultsToggle.Checked && resultsToggle.Visible,
                    "Scan Robot must appear above the optional hits and activity panel.");
                int[] enabledRows = scanGrid.GetRowHeights();
                bool logging = Field<CheckBox>(form, "_chkLog").Checked;
                resultsControl.SelectedIndex = 1;
                resultsToggle.Checked = false;
                Application.DoEvents();
                int[] hiddenRows = scanGrid.GetRowHeights();
                Check(!resultsControl.Visible && hiddenRows[1] == 0
                    && hiddenRows[0] == enabledRows[0] + enabledRows[1]
                    && Field<CheckBox>(form, "_chkLog").Checked == logging,
                    "Hiding hits and activity gives all its space to Scan Robot without changing logging.");
                spectrumToggle.Checked = false;
                Application.DoEvents();
                var previousSize = form.Size;
                form.Size = new Size(1600, 1000);
                Application.DoEvents();
                Check(splitter.Panel2Collapsed && scanGrid.GetRowHeights()[1] == 0
                    && scanGrid.GetRowHeights()[0] == scanGrid.ClientSize.Height,
                    "Both hidden panels remain collapsed when the window is resized.");
                form.Size = previousSize;
                spectrumToggle.Checked = true;
                Application.DoEvents();
                Check(!splitter.Panel2Collapsed && scanGrid.GetRowHeights()[1] == 0,
                    "Re-enabling spectrum does not reopen hidden hits and activity.");
                Switch(form, OperatingMode.Manual);
                Check(!resultsToggle.Visible, "Hits and activity toggle is limited to Scan mode.");
                Switch(form, OperatingMode.Scan);
                Check(!resultsToggle.Checked && !resultsControl.Visible && scanGrid.GetRowHeights()[1] == 0,
                    "Switching modes preserves the hidden hits and activity panel.");
                resultsToggle.Checked = true;
                Application.DoEvents();
                Check(resultsControl.Visible && resultsControl.SelectedIndex == 1
                    && scanGrid.GetRowHeights().All(height => height > 0),
                    "Re-enabling hits and activity restores its panel.");
                var scanTabs = (TabControl)form.Controls.Find("scanControls", true).Single();
                Check(scanTabs.TabPages.Cast<TabPage>().Select(page => page.Text).SequenceEqual(
                    new[] { "Radio", "Scan Manager", "Detection & Behaviour", "Lockouts" }) &&
                    scanTabs.SelectedIndex == 0, "Scan must open on the first, Radio tab.");
                Check(scanTabs.TabPages[1].Controls[0].Controls.OfType<CardGroupBox>().Select(card => card.Name)
                    .SequenceEqual(new[] { "scan-scan-manager" }) &&
                    scanTabs.TabPages[2].Controls[0].Controls.OfType<CardGroupBox>().Select(card => card.Name)
                    .SequenceEqual(new[] { "scan-detection", "scan-behaviour" }),
                    "Scan Manager must combine control and range in one card.");
                var manager = Field<CardGroupBox>(form, "_cardScanManager");
                foreach (string field in new[] { "_btnScanToggle", "_btnRobotScan", "_btnResume", "_btnLockout",
                    "_lblScanStatus", "_cmbMethod", "_numStart", "_numStop", "_numStep", "_lstPresets" })
                {
                    Control? parent = Field<Control>(form, field);
                    while (parent != null && parent != manager) parent = parent.Parent;
                    Check(parent == manager, $"{field} must be in Scan Manager.");
                }
                scanTabs.SelectedIndex = 1;
                Application.DoEvents();
                var startButton = Field<Button>(form, "_btnScanToggle");
                var method = Field<ComboBox>(form, "_cmbMethod");
                var startRange = Field<NumericUpDown>(form, "_numStart");
                var presets = Field<CheckedPresetList>(form, "_lstPresets");
                Check(startButton.PointToScreen(Point.Empty).Y < method.PointToScreen(Point.Empty).Y
                    && method.PointToScreen(Point.Empty).Y < startRange.PointToScreen(Point.Empty).Y
                    && startRange.PointToScreen(Point.Empty).Y < presets.PointToScreen(Point.Empty).Y,
                    "Scan actions precede range controls and presets in the manager.");
                Check(!ContainsType(form, "DashboardResizeHandle") && !ContainsType(form, "CardResizeGrip"),
                    "Presets must not install card resize handles.");

                splitter.SplitterDistance = splitter.Height - splitter.SplitterWidth - 300 * form.DeviceDpi / 96;
                scanDistance = SpectrumHeight(form);
                var clips = Field<ListView>(form, "_lstRobotClips");
                int clipsHeight = clips.Height;
                int resultsHeight = scanGrid.GetRowHeights()[1];
                int robotHeight = scanGrid.GetRowHeights()[0];
                int scanHeight = scan.Height;
                spectrumToggle.Checked = false;
                Application.DoEvents();
                Check(splitter.Panel2Collapsed && scan.Bounds == splitter.Panel1.ClientRectangle &&
                    splitter.Panel1.Height == splitter.ClientSize.Height && clips.Height > clipsHeight,
                    "Disabling spectrum must immediately return its entire track to the scan workspace and clips.");
                Check(scanGrid.GetRowHeights()[1] == resultsHeight &&
                    scanGrid.GetRowHeights()[0] - robotHeight == scan.Height - scanHeight,
                    "All reclaimed spectrum height must go to the recent clips row.");
                int robotWithResults = scanGrid.GetRowHeights()[0];
                resultsToggle.Checked = false;
                Application.DoEvents();
                Check(scanGrid.GetRowHeights()[1] == 0
                    && scanGrid.GetRowHeights()[0] == robotWithResults + resultsHeight,
                    "Hiding hits and activity also expands Scan Robot when spectrum is disabled.");
                resultsToggle.Checked = true;
                Application.DoEvents();
                Check(scanGrid.GetRowHeights()[1] == resultsHeight,
                    "Re-enabling hits and activity restores its height with spectrum disabled.");
                foreach (Size size in new[] { new Size(700, 500), new Size(1600, 1000) })
                {
                    form.Size = size;
                    Application.DoEvents();
                    Check(splitter.Panel2Collapsed && splitter.Panel1.Height == splitter.ClientSize.Height &&
                        scan.Bounds == splitter.Panel1.ClientRectangle,
                        "A resized collapsed workspace must have no empty spectrum track.");
                    Check(scanGrid.GetRowHeights().All(height => height > 0),
                        "Visible scan rows must retain space after resizing the collapsed workspace.");
                }
                Switch(form, OperatingMode.Manual);
                Check(!splitter.Panel2Collapsed, "Manual must retain its spectrum pane when acquisition is off.");
                Switch(form, OperatingMode.Scan);
                Check(splitter.Panel2Collapsed, "Returning to Scan must restore the collapsed spectrum track.");
                spectrumToggle.Checked = true;
                Application.DoEvents();
                Check(!splitter.Panel2Collapsed && Math.Abs(SpectrumHeight(form) - scanDistance) <= 2,
                    "Re-enabling spectrum must restore its saved height.");
                scanTabs.SelectedIndex = 1;
                Switch(form, OperatingMode.Manual);
                CheckUpperViewport(form);
                Check(manual.Visible && !scan.Visible && tape.Visible, "Manual must hide scan and show the tape.");
                Check(form.Controls.Find("numFrequency", true).Single().Parent == tape,
                    "The manual tape must contain the live frequency selector.");
                var radio = Field<CardGroupBox>(form, "groupBox1");
                CheckChildrenFit(radio.Controls[0]);
                CheckChildrenFit(tape);
                splitter.SplitterDistance = 320 * form.DeviceDpi / 96;
                manualDistance = splitter.SplitterDistance;
                Switch(form, OperatingMode.Scan);
                Check(scanTabs.SelectedIndex == 0, "Returning to Scan must select Radio.");
                Check(Math.Abs(SpectrumHeight(form) - scanDistance) <= 2,
                    $"Scan spectrum height must be restored independently ({SpectrumHeight(form)} vs {scanDistance}).");
                Switch(form, OperatingMode.Manual);
                Check(Math.Abs(splitter.SplitterDistance - manualDistance) <= 2,
                    $"Manual distance must be restored independently ({splitter.SplitterDistance} vs {manualDistance}).");
                foreach (Size size in new[] { new Size(1200, 800), new Size(700, 500), new Size(1600, 1000) })
                {
                    form.Size = size;
                    Application.DoEvents();
                    CheckUpperViewport(form);
                    CheckChildrenFit(radio.Controls[0]);
                    CheckChildrenFit(tape);
                    CheckChildrenFit(Field<CardGroupBox>(form, "groupBox6").Controls[0]);
                    Check(splitter.Panel1.Bounds.Bottom <= splitter.Panel2.Bounds.Top,
                        "Splitter regions must not overlap.");
                    Check(Field<Panel>(form, "_workspaceScroll").AutoScroll, "Small windows must be scrollable.");
                    Check(splitter.Panel1MinSize <= splitter.SplitterDistance &&
                        splitter.SplitterDistance <= splitter.Height - splitter.Panel2MinSize - splitter.SplitterWidth,
                        "Splitter must remain within its minimum sizes.");
                    Switch(form, OperatingMode.Scan);
                    CheckUpperViewport(form);
                    var tabs = (TabControl)form.Controls.Find("scanControls", true).Single();
                    for (int i = 0; i < tabs.TabCount; i++)
                    {
                        tabs.SelectedIndex = i;
                        Application.DoEvents();
                        var viewport = (Panel)tabs.SelectedTab!.Controls[0];
                        var cards = viewport.Controls.OfType<CardGroupBox>().ToArray();
                        foreach (var card in cards)
                            CheckChildrenFit(card.Controls[0]);
                        if (cards.Length == 2)
                        {
                            Check(cards[0].Bottom <= cards[1].Top, "Combined cards must not overlap.");
                            viewport.ScrollControlIntoView(cards[1]);
                            Application.DoEvents();
                            Check(cards[1].Top < viewport.ClientSize.Height && cards[1].Bottom > 0,
                                "The second combined card must be reachable by scrolling.");
                        }
                    }
                    var robotCard = Field<CardGroupBox>(form, "_cardRobot");
                    CheckChildrenFit(robotCard.Controls[0]);
                    var results = (TabControl)form.Controls.Find("scanResults", true).Single();
                    for (int i = 0; i < results.TabCount; i++)
                    {
                        results.SelectedIndex = i;
                        Application.DoEvents();
                        var card = results.SelectedTab!.Controls[0].Controls.OfType<CardGroupBox>().Single();
                        CheckChildrenFit(card.Controls[0]);
                    }
                    Switch(form, OperatingMode.Manual);
                }
                Call(form, "ResetModeLayout");
                Switch(form, OperatingMode.Scan);
                Check(Math.Abs(SpectrumHeight(form) - scanDistance) <= 2, "Resetting Manual must not reset Scan.");

                var robot = Field<RobotController>(form, "_robot");
                var pipeline = new ReceiverPipeline(2_400_000);
                SetField(form, "_pipeline", pipeline);
                robot.Config.RecordClips = true;
                robot.Config.ClipFolder = Path.Combine(directory, "clips");
                robot.Config.MinFreeGb = 0;
                Field<CheckBox>(form, "_chkLog").Checked = false;
                robot.AttachPipeline(pipeline);
                Call(form, "UpdateControlsState", true);
                Field<Button>(form, "btnStop").Enabled = true;
                Call(form, "ToggleScan", true);
                var scanner = Field<SignalScanner>(form, "_scanner");
                Check(scanner.State == ScanState.Scanning && pipeline.AudioTap != null,
                    "Robot scan must be active before switching.");
                Call(scanner, "Lock", 0, 15d);
                Check(scanner.State == ScanState.Locked && robot.Recorder.IsRecording,
                    "Robot recording must be active before switching.");
                Switch(form, OperatingMode.Manual);
                Check(scanner.State == ScanState.Idle && pipeline.AudioTap == null &&
                    !robot.Recorder.IsRecording && scanner.ExtraLockout == null &&
                    !Field<System.Windows.Forms.Timer>(form, "_scanTimer").Enabled &&
                    !Field<System.Windows.Forms.Timer>(form, "_robotTimer").Enabled,
                    "Manual mode must stop scanning and detach the robot.");
                Switch(form, OperatingMode.Scan);
                Check(Field<System.Windows.Forms.Timer>(form, "_robotTimer").Enabled, "Scan mode must restore robot refresh.");
                Switch(form, OperatingMode.Manual);
                splitter.SplitterDistance = 340 * form.DeviceDpi / 96;
                manualDistance = splitter.SplitterDistance;
            }
            using (var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "dashboard-layout.json"))))
            {
                var names = json.RootElement.EnumerateObject().Select(p => p.Name).Order().ToArray();
                Check(names.SequenceEqual(new[] { "HiddenRecentClipColumns", "ManualSplitterDistance", "ScanSplitterDistance", "Version" }),
                    "Saved layouts must contain per-mode splitter distances and recent clip column preferences.");
            }
            using (var form = CreateForm(directory))
            {
                Check(Math.Abs(SpectrumHeight(form) - scanDistance) <= 2,
                    "Scan splitter must persist across restarts.");
                Switch(form, OperatingMode.Manual);
                Check(Math.Abs(Field<SplitContainer>(form, "_workspace").SplitterDistance - manualDistance) <= 2,
                    "Manual splitter must persist across restarts.");
                Call(form, "ResetModeLayout");
            }
            using (var form = CreateForm(directory))
            {
                Switch(form, OperatingMode.Manual);
                Check(Field<SplitContainer>(form, "_workspace").SplitterDistance != manualDistance,
                    "Manual reset must persist across restarts.");
                Switch(form, OperatingMode.Scan);
                Check(Math.Abs(SpectrumHeight(form) - scanDistance) <= 2,
                    "Resetting Manual must preserve the saved Scan distance.");
            }
            foreach (int distance in new[] { -100, 1, 20000 })
            {
                File.WriteAllText(Path.Combine(directory, "dashboard-layout.json"),
                    $"{{\"Version\":2,\"ScanSplitterDistance\":{distance},\"ManualSplitterDistance\":{distance}}}");
                using var form = CreateForm(directory);
                foreach (OperatingMode mode in Enum.GetValues<OperatingMode>())
                {
                    Switch(form, mode);
                    CheckUpperViewport(form);
                    int restored = SpectrumHeight(form) * 96 / form.DeviceDpi;
                    Check(restored >= 259 && restored <= 401, $"Saved spectrum heights must be clamped: {mode} {restored}.");
                    Call(form, "ResetModeLayout");
                    CheckUpperViewport(form);
                    int reset = SpectrumHeight(form) * 96 / form.DeviceDpi;
                    Check(Math.Abs(reset - 280) <= 1, "Reset must restore a compact, paintable spectrum strip.");
                }
            }
            using (var form = CreateForm(directory))
            {
                var toggle = Field<CheckBox>(form, "chkSpectrumEnabled");
                toggle.Checked = false;
                Call(form, "ResetModeLayout");
                Check(Field<SplitContainer>(form, "_workspace").Panel2Collapsed,
                    "Reset must not reopen a disabled spectrum.");
                toggle.Checked = true;
                Application.DoEvents();
                Check(Math.Abs(SpectrumHeight(form) * 96 / form.DeviceDpi - 280) <= 1,
                    "Reopening after a collapsed reset must restore the default clamped height.");
            }
            Console.WriteLine("Preset layout checks passed.");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static Form1 CreateForm(string directory)
    {
        var ctor = typeof(Form1).GetConstructor(Private, null, new[] { typeof(string) }, null)!;
        var form = (Form1)ctor.Invoke(new object[] { directory });
        form.ShowInTaskbar = false;
        form.Show();
        Application.DoEvents();
        var splitter = Field<SplitContainer>(form, "_workspace");
        Check(splitter.Panel2Collapsed && Field<Panel>(form, "_scanRegion").Height == splitter.ClientSize.Height,
            "Scan must start with the disabled spectrum track collapsed.");
        Check(Field<TableLayoutPanel>(form, "_scanGrid").GetRowHeights().All(height => height > 0),
            "Visible scan rows must not collapse when the spectrum is initially disabled.");
        Field<CheckBox>(form, "chkSpectrumEnabled").Checked = true;
        Application.DoEvents();
        return form;
    }

    private static bool ContainsType(Control root, string name) =>
        root.GetType().Name == name || root.Controls.Cast<Control>().Any(c => ContainsType(c, name));
    private static int SpectrumHeight(Form1 form)
    {
        var splitter = Field<SplitContainer>(form, "_workspace");
        return Field<OperatingMode>(form, "_operatingMode") == OperatingMode.Scan
            ? splitter.Height - splitter.SplitterWidth - splitter.SplitterDistance
            : splitter.SplitterDistance;
    }

    private static void CheckUpperViewport(Form1 form)
    {
        var splitter = Field<SplitContainer>(form, "_workspace");
        var card = Field<CardGroupBox>(form, "groupBox6");
        var plot = Field<SpectrumDisplay>(form, "picSpectrum");
        var scan = Field<OperatingMode>(form, "_operatingMode") == OperatingMode.Scan;
        var spectrumPanel = scan ? splitter.Panel2 : splitter.Panel1;
        var otherPanel = scan ? splitter.Panel1 : splitter.Panel2;
        Check(card.Visible && card.Enabled && card.Parent!.ClientRectangle.Contains(card.Bounds),
            $"Spectrum card must be inside its viewport: {card.Bounds} in {card.Parent!.ClientRectangle}.");
        Check(plot.Visible && plot.Enabled && plot.Height >= 100 && plot.Width >= 100,
            $"Spectrum plot must be visible and paintable: {plot.Bounds}.");
        Check(card.Dock == DockStyle.Fill && card.Parent == spectrumPanel &&
            card.Location == Point.Empty, "Spectrum must fill its panel directly, without a scroll canvas offset.");
        Check(spectrumPanel.RectangleToScreen(spectrumPanel.ClientRectangle)
            .Contains(plot.RectangleToScreen(plot.ClientRectangle)), "The spectrum must not be below a scrollbar.");
        Check(scan ? otherPanel.Bottom <= spectrumPanel.Top : spectrumPanel.Bottom <= otherPanel.Top,
            "Scan must put the spectrum below the other tiles; Manual must keep it above.");
        var host = Field<Panel>(form, "_workspaceScroll");
        var toolbar = form.Controls.Cast<Control>().Single(c => c.Dock == DockStyle.Top);
        var status = Field<Label>(form, "lblStatus");
        Check(host.Top == toolbar.Bottom && host.Bottom <= status.Top,
            "The fill host must occupy only the space between the toolbar and status bar.");
    }
    private static void CheckChildrenFit(Control parent)
    {
        var children = parent.Controls.Cast<Control>().Where(c => c.Visible).ToArray();
        if (parent is TableLayoutPanel)
            for (int i = 0; i < children.Length; i++)
                for (int j = i + 1; j < children.Length; j++)
                    Check(!children[i].Bounds.IntersectsWith(children[j].Bounds),
                        $"Controls overlap in {parent.GetType().Name}: {children[i].Text} / {children[j].Text}.");
        foreach (Control child in children)
        {
            Check(child.Left >= 0 && child.Top >= 0 && child.Right <= parent.ClientSize.Width &&
                child.Bottom <= parent.ClientSize.Height,
                $"{child.GetType().Name} '{child.Text}' is clipped: {child.Bounds} in {parent.GetType().Name} {parent.ClientSize}.");
            if (child is FlowLayoutPanel or TableLayoutPanel)
                CheckChildrenFit(child);
        }
    }
    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, Private)!.GetValue(instance)!;
    private static void SetField(object instance, string name, object value) =>
        instance.GetType().GetField(name, Private)!.SetValue(instance, value);
    private static void Call(object instance, string name, params object[] args) =>
        instance.GetType().GetMethod(name, Private)!.Invoke(instance, args);
    private static void Switch(Form1 form, OperatingMode mode)
    {
        Call(form, "SwitchMode", mode);
        Application.DoEvents();
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
