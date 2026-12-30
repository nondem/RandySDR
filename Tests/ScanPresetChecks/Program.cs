using System.Reflection;
using System.Text.Json;
using RandySDR;

internal static class Program
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
#pragma warning disable WFO5001
        Application.SetColorMode(SystemColorMode.Dark);
#pragma warning restore WFO5001
        if (args.Contains("--settling-only"))
        {
            Console.WriteLine("Checking startup settling...");
                CheckStartupSettling();
            Console.WriteLine("Checking band handoffs...");
            CheckMultipleRangeHandoffs();
            Console.WriteLine("Checking watchdog...");
            CheckAutomaticRetryAndWatchdog();
            Console.WriteLine("Checking retune generations...");
            CheckRetuneGeneration();
            Console.WriteLine("Settling checks passed.");
            return;
        }
        CheckStartupSettling();
        CheckMultipleRangeHandoffs();
        CheckHoldBehavior();
        CheckAutomaticRetryAndWatchdog();
        CheckRetuneGeneration();
        CheckDurableDetectionLog();
        string directory = Path.Combine(Path.GetTempPath(), "RandySDR-scan-check-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var constructor = typeof(Form1).GetConstructor(PrivateInstance, null, new[] { typeof(string) }, null)!;
            using var form = (Form1)constructor.Invoke(new object[] { directory });
            form.ShowInTaskbar = false;
            form.Show();
            Application.DoEvents();
            var presets = Field<CheckedPresetList>(form, "_lstPresets");
            var auto = Field<CheckBox>(form, "_chkAutoMode");
            var nfm = Field<RadioButton>(form, "rdoDemodNarrowFm");
            var am = Field<RadioButton>(form, "rdoDemodAm");
            var settings = Field<ScanSettings>(form, "_scanSettings");
            var robot = Field<RobotController>(form, "_robot");
            var tabs = form.Controls.Find("tabsRobot", true).OfType<TabControl>().Single();
            Check(tabs.TabPages.Cast<TabPage>().Select(p => p.Text).SequenceEqual(
                new[] { "Recent clips", "Lockouts" }),
                "The robot must have separate clips and lockout tabs.");
            Check(Field<ListView>(form, "_lstRobotLockouts").Parent!.Parent == tabs.TabPages[1]
                && !Field<ListView>(form, "_lstRobotLockouts").CheckBoxes,
                "The lockout tab must contain a selection list without delete checkboxes.");
            var robotCard = Field<CardGroupBox>(form, "_cardRobot");
            robotCard.Size = new Size(420 * form.DeviceDpi / 96, 560 * form.DeviceDpi / 96);
            Application.DoEvents();
            Check(Field<ListView>(form, "_lstRobotClips").Height >= 100,
                "The clips tab must leave usable space for its list on a narrow card.");
            var clipsLayout = (TableLayoutPanel)tabs.TabPages[0].Controls[0];
            foreach (var actionRow in clipsLayout.Controls.OfType<FlowLayoutPanel>())
                foreach (Control button in actionRow.Controls)
                    Check(button.Right <= actionRow.ClientSize.Width && button.Bottom <= actionRow.ClientSize.Height,
                        $"Clip action '{button.Text}' must remain reachable on a narrow card.");
            tabs.SelectedIndex = 1;
            Application.DoEvents();
            Check(Field<ListView>(form, "_lstRobotLockouts").Height >= 100,
                "The lockout tab must leave usable space for its list on a narrow card.");
            var lockList = Field<ListView>(form, "_lstRobotLockouts");
            long suggestion = robot.Store.AddLockout(999, 150_000_000, "test", "suggested", DateTime.UtcNow);
            Call(form, "RefreshRobotLists");
            lockList.Items.Cast<ListViewItem>().Single(i => (long)i.Tag! == suggestion).Selected = true;
            static IEnumerable<Control> Descendants(Control parent) =>
                parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
            var accept = Descendants(form).OfType<Button>().Single(b => b.Text == "Accept");
            var restore = Descendants(form).OfType<Button>().Single(b => b.Text == "Restore");
            Check(accept.Enabled && restore.Enabled, "A selected suggestion must enable lockout actions.");
            robot.AcceptSuggestion(suggestion);
            Call(form, "RefreshRobotLists");
            Check(!accept.Enabled && restore.Enabled, "An active lockout can be restored but not accepted again.");
            robot.RestoreLockout(suggestion);
            Call(form, "RefreshRobotLists");
            tabs.SelectedIndex = 0;
            Application.DoEvents();
            typeof(Form1).GetField("_confirmClipDeletion", PrivateInstance)!.SetValue(form, (Func<string, bool>)(_ => true));
            var clip = new ClipResult(new ClipInfo(1, 146_520_000, "NFM", 10), Path.Combine(directory, "test.wav"),
                DateTime.UtcNow, 2, 2, "released", false);
            long clipId = robot.Store.InsertClip(clip, ClipAnalyzer.Analyze(new float[ClipRecorder.SampleRate * 2], ClipRecorder.SampleRate), 1);
            Call(form, "RefreshRobotLists");
            var clipList = Field<ListView>(form, "_lstRobotClips");
            var row = clipList.Items.Cast<ListViewItem>().Single(i => (long)i.Tag! == clipId);
            robot.Store.SetDecodeMetadata(clipId, SignalKind.DigitalVoice, "Test metadata");
            row.Selected = true;
            var inspectorToggle = form.Controls.Find("toggleInspector", true).OfType<Button>().Single();
            inspectorToggle.PerformClick();
            Application.DoEvents();
            var clipWorkspace = Field<SplitContainer>(form, "_clipWorkspace");
            Check(!clipWorkspace.Panel2Collapsed &&
                clipWorkspace.Panel1.Right <= clipWorkspace.Panel2.Left &&
                clipWorkspace.Panel1.Width >= clipWorkspace.Panel1MinSize &&
                clipWorkspace.Panel2.Width >= clipWorkspace.Panel2MinSize,
                $"The inspector must open beside the clip list without overlap: collapsed={clipWorkspace.Panel2Collapsed}, first={clipWorkspace.Panel1.Bounds}, second={clipWorkspace.Panel2.Bounds}, size={clipWorkspace.ClientSize}, button={inspectorToggle.Enabled}/{inspectorToggle.Visible}.");
            Check(form.Controls.Find("inspectorDecode", true).Single().Text.Contains("Test metadata"),
                "The inspector must show selected clip decode metadata.");
            Check(form.Controls.Find("inspectorDiagnostics", true).Single().Text.Contains("End reason: released"),
                "The inspector must show selected clip skip and lockout diagnostics.");
            robot.Logger.LogInfo("ScreenerBot", "Automatically skipped 146.5200 MHz", "no-speech");
            Call(form, "RobotTick");
            Check(form.Controls.Find("inspectorDiagnostics", true).Single().Text.Contains("no-speech"),
                "The inspector must refresh recent automatic skip diagnostics.");
            foreach (int width in new[] { 650, 420 })
            {
                robotCard.Width = width * form.DeviceDpi / 96;
                Application.DoEvents();
                Check(clipWorkspace.Panel1.Right <= clipWorkspace.Panel2.Left &&
                    clipWorkspace.Panel1.Width >= clipWorkspace.Panel1MinSize &&
                    clipWorkspace.Panel2.Width >= clipWorkspace.Panel2MinSize,
                    "Inspector tracks must stay within bounds while resizing.");
            }
            inspectorToggle.PerformClick();
            Application.DoEvents();
            Check(clipWorkspace.Panel2Collapsed && clipWorkspace.Panel1.Width == clipWorkspace.ClientSize.Width,
                "Collapsing the inspector must return its full track to the clip list.");
            robot.Store.SetDecodeMetadata(clipId, null, null);
            Check(clipList.MultiSelect && clipList.CheckBoxes, "Clip list must support multiple selection and delete marks.");
            Check(clipList.Columns.Cast<ColumnHeader>().Select(c => c.Text).SequenceEqual(
                new[] { "Mark", "Time", "MHz", "Class", "Sec", "Status", "Category", "Urgency", "Band / Use", "Transcript", "Signal kind", "Digital decode", "Clues" })
                && row.SubItems.Count == clipList.Columns.Count,
                "Each clip value must have its matching visible column.");
            Check(clipList.Columns[5].Text == "Status" && row.SubItems[3].Text == "CARRIER"
                && row.SubItems[5].Text == "non-voice" && row.SubItems[8].Text == "2m • Simplex call"
                && clipList.Columns[8].Text == "Band / Use" && row.SubItems[9].Text == "",
                "Clip list must show the non-voice result and status separately from the transcript.");
            robot.Store.SetTranscript(clipId, "test transcript");
            robot.Store.SetClassification(clipId, "amateur", 0, "test", 0.8);
            Call(form, "RefreshRobotLists");
            row = clipList.Items.Cast<ListViewItem>().Single(i => (long)i.Tag! == clipId);
            Check(row.SubItems[5].Text == "classified" && row.SubItems[6].Text == "amateur"
                && row.SubItems[9].Text == "test transcript" && clipList.Columns[9].Text == "Transcript",
                "Clip status must remain visible alongside a transcript.");
            _ = clipList.Handle;
            row.Checked = true;
            Call(form, "RefreshRobotLists");
            row = clipList.Items.Cast<ListViewItem>().Single(i => (long)i.Tag! == clipId);
            Check(row.Checked && !clipList.OwnerDraw, "Delete marks must remain visible after refresh.");
            row.Checked = false;
            long voiceId = robot.Store.InsertClip(clip, ClipAnalyzer.Analyze(new float[ClipRecorder.SampleRate * 2], ClipRecorder.SampleRate), 1);
            robot.Store.SetClass(voiceId, "VOICE");
            Call(form, "RefreshRobotLists");
            var deleteJunk = Descendants(form).OfType<Button>().Single(b => b.Text == "Delete junk");
            typeof(Button).GetMethod("OnClick", PrivateInstance)!.Invoke(deleteJunk, new object[] { EventArgs.Empty });
            Check(!robot.Store.GetClip(clipId)!.Deleted && !robot.Store.GetClip(voiceId)!.Deleted,
                "Delete junk must keep transcribed and voice clips.");
            robot.Store.SetTranscript(clipId, "");
            typeof(Button).GetMethod("OnClick", PrivateInstance)!.Invoke(deleteJunk, new object[] { EventArgs.Empty });
            Check(robot.Store.GetClip(clipId)!.Deleted && !robot.Store.GetClip(voiceId)!.Deleted,
                "Delete junk must delete carrier clips but keep voice clips.");
            long starredId = robot.Store.InsertClip(clip, ClipAnalyzer.Analyze(new float[ClipRecorder.SampleRate * 2], ClipRecorder.SampleRate), 1);
            robot.Store.SetStar(starredId, true);
            long pendingId = robot.Store.InsertClip(clip, ClipAnalyzer.Analyze(new float[ClipRecorder.SampleRate * 2], ClipRecorder.SampleRate), 1, true);
            Call(form, "RefreshRobotLists");
            typeof(Button).GetMethod("OnClick", PrivateInstance)!.Invoke(deleteJunk, new object[] { EventArgs.Empty });
            Check(!robot.Store.GetClip(starredId)!.Deleted && !robot.Store.GetClip(pendingId)!.Deleted,
                "Delete junk must keep starred and pending-AI carrier clips.");
            long flaggedId = robot.Store.InsertClip(clip, null, 2);
            robot.Store.SetRejectedTranscript(flaggedId, "*train noise*");
            long digitalId = robot.Store.InsertClip(clip with { SignalKind = SignalKind.DataBurst }, null, 3);
            robot.Store.SetRejectedTranscript(digitalId, "*noise*");
            Call(form, "RefreshRobotLists");
            row = clipList.Items.Cast<ListViewItem>().Single(i => (long)i.Tag! == flaggedId);
            Check(row.SubItems[3].Text == "NOISE" && row.SubItems[5].Text == "transcript-junk" &&
                clipList.Columns[10].Text == "Signal kind" &&
                clipList.Items.Cast<ListViewItem>().Single(i => (long)i.Tag! == digitalId).SubItems[10].Text == "DataBurst",
                "The grid must show transcript-junk status and signal kind separately.");
            foreach (ListViewItem item in clipList.SelectedItems) item.Selected = false;
            row.Selected = true;
            Check(form.Controls.Find("inspectorDetails", true).Single().Text.Contains("*train noise*"),
                "The inspector must retain the rejected transcript for review.");
            typeof(Button).GetMethod("OnClick", PrivateInstance)!.Invoke(deleteJunk, new object[] { EventArgs.Empty });
            Check(robot.Store.GetClip(flaggedId)!.Deleted && !robot.Store.GetClip(digitalId)!.Deleted,
                "Delete junk must include flagged clips but protect digital metadata.");
            CheckClipDeletion(form, robot, directory);
            CheckDeleteAllClips(form, robot, directory);
            CheckMultiplePresetSelection(form, settings);

            CheckPreset(form, presets, settings, nfm, "Law Enforcement VHF", 136, 174, 1.25, 30_200);
            CheckWeatherExclusion(settings);
            Call(form, "SelectModeForBand", 136.5);
            Check(nfm.Checked, "VHF preset must override the overlapping airband AM rule.");

            string json = JsonSerializer.Serialize(settings);
            var restored = JsonSerializer.Deserialize<ScanSettings>(json)!;
            settings.StartMHz = restored.StartMHz;
            settings.StopMHz = restored.StopMHz;
            settings.StepKHz = restored.StepKHz;
            settings.AutoSelectMode = restored.AutoSelectMode;
            settings.PresetName = restored.PresetName;
            Call(form, "LoadScanSettingsToUi");
            Check(presets.Items[presets.PresetIndex]!.ToString()!.StartsWith("Law Enforcement VHF"), "VHF preset should restore from saved settings.");
            CheckWeatherExclusion(settings);
            Call(form, "SelectModeForBand", 136.5);
            Check(nfm.Checked, "Restored VHF preset must retain narrow-FM selection.");

            auto.Checked = false;
            am.Checked = true;
            settings.LogDetections = false;
            Call(form, "OnScanLocked", 136_500_000d, 15d);
            Check(am.Checked, "Disabling automatic mode must preserve the user's selected mode.");

            CheckPreset(form, presets, settings, nfm, "Law Enforcement UHF", 450, 470, 6.25, 3_201);
            Call(form, "SelectModeForBand", 465d);
            Check(nfm.Checked, "UHF preset should select narrow FM.");

            Field<NumericUpDown>(form, "_numStep").Value = 5m;
            Check(presets.PresetIndex == 0 && settings.PresetName == null, "Editing a preset must switch to custom.");
            Field<NumericUpDown>(form, "_numStart").Value = 136m;
            Field<NumericUpDown>(form, "_numStop").Value = 174m;
            Check(BuildChannels(settings).Contains(162_400_000), "Custom scanning must not inherit the weather exclusion.");
            Call(form, "SelectModeForBand", 136.5);
            Check(am.Checked, "Custom ranges must retain normal airband mode selection.");

            settings.PresetName = restored.PresetName;
            Call(form, "LoadScanSettingsToUi");
            Check(presets.PresetIndex == 0, "A saved preset name must not override a changed frequency grid.");

            presets.SetCheckedIndices(new[] { 6 });
            Check(settings.UseCbChannels && am.Checked, "The CB preset must retain its channel plan and AM mode.");
            CheckCbPlan(form, presets, auto, settings);

            presets.SetCheckedIndices(new[] { Enumerable.Range(0, presets.Items.Count)
                .Single(i => presets.Items[i]!.ToString()!.StartsWith("NOAA weather")) });
            var weather = BuildChannels(settings);
            Check(weather.Count == 7 && weather[0] == 162_400_000 && weather[^1] == 162_550_000,
                "The NOAA preset must continue scanning all seven weather channels.");

            CheckPresetModes(form, presets, auto, settings);
            settings.AutoSelectMode = false;
            settings.LogDetections = true;
            try
            {
                var previousScanLog = Field<ScanDetectionLog?>(form, "_scanLog");
                long previousEntryCount = previousScanLog?.Count ?? 0;
                for (int i = 0; i <= ScanDetectionLog.MaxRecentEntries; i++)
                    Call(form, "OnScanLocked", 146_520_000d + i * 1_000, 10d);
                var scanLog = Field<ScanDetectionLog>(form, "_scanLog");
                int visibleLogRows = Field<ListView>(form, "_lstLog").Items.Count;
                Check(scanLog.Count - previousEntryCount == ScanDetectionLog.MaxRecentEntries + 1
                    && visibleLogRows == ScanDetectionLog.MaxRecentEntries,
                    $"The scanner must retain the full session log while bounding visible detection rows (saved {scanLog.Count}, shown {visibleLogRows}).");
            }
            finally
            {
                Field<ScanDetectionLog?>(form, "_scanLog")?.Dispose();
            }
            Console.WriteLine("Scan preset, channel grid, mode and persistence checks passed.");
        }

        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, true);
        }
    }

    private static void CheckDurableDetectionLog()
    {
        string directory = Path.Combine(Path.GetTempPath(), "RandySDR-detection-log-" + Guid.NewGuid());
        string exportPath = Path.Combine(directory, "export.csv");
        try
        {
            using (var log = new ScanDetectionLog(directory))
            {
                log.Append(new ScanDetectionLogEntry(DateTime.UtcNow, 146.52, 10, "USB, mode", "A \"1\""));
                log.Append(new ScanDetectionLogEntry(DateTime.UtcNow, 146.525, 11, "NFM", ""));
                log.ExportTo(exportPath);
                var lines = File.ReadAllLines(exportPath);
                Check(lines.Length == 3 && lines[1].Contains("\"USB, mode\"")
                    && lines[1].Contains("\"A \"\"1\"\"\""),
                    "Detection CSV export must preserve all rows and escape comma/quote fields.");
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static void CheckMultiplePresetSelection(Form1 form, ScanSettings settings)
    {
        ((TabControl)form.Controls.Find("scanControls", true).Single()).SelectedIndex = 1;
        Application.DoEvents();
        var presets = Field<CheckedPresetList>(form, "_lstPresets");
        _ = presets.Handle;
        presets.SetCheckedIndices(Array.Empty<int>());
        Check(presets.Visible && presets.CheckOnClick, "Band presets must be an always-visible checklist.");
        presets.SetItemChecked(1, true);
        Application.DoEvents();
        presets.SetItemChecked(9, true);
        Application.DoEvents();
        Check(presets.CheckedPresetIndices.SequenceEqual(new[] { 1, 9 })
            && settings.PresetNames.Count == 2, "Checkboxes must select multiple preset ranges.");
        presets.SelectedIndex = 6;
        Check(presets.CheckedPresetIndices.SequenceEqual(new[] { 1, 9 }),
            "Moving the list highlight must not change checked bands.");
        presets.SetItemChecked(9, false);
        Application.DoEvents();
        Check(presets.CheckedPresetIndices.SequenceEqual(new[] { 1 }) && settings.PresetNames.Count == 0,
            "Unchecking a band must retain the other selected range.");
        presets.SetItemChecked(9, true);
        Application.DoEvents();
        var ranges = (IReadOnlyList<ScanRange>)typeof(Form1).GetMethod("SelectedScanRanges", PrivateInstance)!.Invoke(form, null)!;
        Check(ranges.Count == 2 && ranges[0].StepKHz == 200 && ranges[1].StepKHz == 1.25,
            "Each selected preset must retain its own frequency grid.");

        var saved = JsonSerializer.Deserialize<ScanSettings>(JsonSerializer.Serialize(settings))!;
        presets.SetItemChecked(0, true);
        Application.DoEvents();
        Check(presets.CheckedPresetIndices.Count == 0 && presets.GetItemChecked(0),
            "Checking Custom must clear the selected preset bands.");
        settings.StartMHz = saved.StartMHz;
        settings.StopMHz = saved.StopMHz;
        settings.StepKHz = saved.StepKHz;
        settings.PresetName = saved.PresetName;
        settings.UseCbChannels = saved.UseCbChannels;
        settings.PresetNames = saved.PresetNames;
        Call(form, "LoadScanSettingsToUi");
        Check(presets.CheckedPresetIndices.SequenceEqual(new[] { 1, 9 }), "Multiple preset selections must survive a settings reload.");
        Field<NumericUpDown>(form, "_numStep").Value = 100;
        Check(presets.CheckedPresetIndices.Count == 0 && settings.PresetNames.Count == 0 && settings.PresetName == null,
            "Editing a range must clear preset selections and scan a custom grid.");
    }

    private static void CheckMultipleRangeHandoffs()
    {
        using var pipeline = new ReceiverPipeline(2_400_000);
        var settings = new ScanSettings
        {
            Method = ScanMethod.TuneEachChannel, SettleMs = 120, AutoThreshold = false, ThresholdDb = 40
        };
        var ranges = new[]
        {
            new ScanRange("FM", 100, 100.025, 25, false),
            new ScanRange("VHF", 136, 136.025, 25, false),
            new ScanRange("CB", 26.065, 28.305, 10, true)
        };
        long now = 0;
        var constructor = typeof(SignalScanner).GetConstructor(PrivateInstance, null,
            new[] { typeof(ScanSettings), typeof(Action<uint>), typeof(Func<ReceiverPipeline>), typeof(Func<int>), typeof(Func<long>) }, null)!;
        var scanner = (SignalScanner)constructor.Invoke(new object[]
        {
            settings, (Action<uint>)(_ => { }), (Func<ReceiverPipeline?>)(() => pipeline),
            (Func<int>)(() => 2_400_000), (Func<long>)(() => now)
        });
        var visited = new List<string?>();
        scanner.RangeChanged += range => visited.Add(range.PresetName);
        Check(scanner.Start(out string error, ranges), $"Multi-range scan failed: {error}");
        Check(scanner.ChannelHz.Count == 229 && scanner.ChannelHz[0] == 26_065_000
            && scanner.ChannelHz[^1] == 136_025_000, "The graph channel grid must include and sort all ranges.");
        Check(scanner.CurrentRange == ranges[0] && scanner.CurrentStepHz == 25_000,
            "Scanning must begin in the first selected range.");

        var noise = new byte[8192];
        new Random(23).NextBytes(noise);
        SetField(pipeline, "_lastIqData", noise);
        SetField(scanner, "_startupSettling", false);
        var learned = Field<double[]>(scanner, "_hopThresholdDb");
        learned[0] = 7;
        learned[2] = 20;
        SetField(scanner, "_hopIndex", 1);
        Call(scanner, "MeasureHop", pipeline);
        Check(scanner.CurrentRange == ranges[1] && scanner.IsBandSettling
            && visited.SequenceEqual(new[] { "FM", "VHF" }), "Finishing a range must start the next range with a settling delay.");
        settings.AutoThreshold = true;
        Check(scanner.EffectiveThresholdDb == 17, "Each band must use only its own learned detection threshold.");
        settings.AutoThreshold = false;
        PublishFresh(pipeline, noise);
        now = 119;
        scanner.Tick();
        Check(scanner.IsBandSettling && scanner.CurrentHz == 136_300_000,
            "The next range must respect the configured minimum handoff delay.");
        now = 120;
        scanner.Tick();
        Check(!scanner.IsBandSettling && scanner.CurrentHz == 136_325_000,
            "A same-path band handoff resumes after the floor and a fresh frame.");
        now = 240;
        PublishFresh(pipeline, noise);
        scanner.Tick();
        Check(scanner.CurrentRange == ranges[2] && scanner.IsBandSettling && scanner.CurrentStepHz == 10_000,
            "The CB handoff must retain its own channel plan and step.");
        SetField(scanner, "_hopIndex", 228);
        SetField(pipeline, "_lastIqData", noise);
        Call(scanner, "MeasureHop", pipeline);
        Check(scanner.CurrentRange == ranges[0] && scanner.SweepCount == 1 && scanner.IsBandSettling,
            "A completed multi-band sweep must return to the first band and settle again.");
        scanner.Stop();

        settings.Method = ScanMethod.WidebandFft;
        var overlapping = new[]
        {
            new ScanRange("NOAA", 162.4, 162.55, 25, false),
            new ScanRange(ScanSettings.LawEnforcementVhfPresetName, 136, 174, 1.25, false)
        };
        Check(scanner.Start(out error, overlapping), $"Overlapping wideband scan failed: {error}");
        var hops = ((System.Collections.IEnumerable)Field<object>(scanner, "_hops")).Cast<object>().ToArray();
        var allIndices = hops.SelectMany(h => (int[])h.GetType().GetProperty("Channels")!.GetValue(h)!).ToArray();
        Check(scanner.ChannelHz.Count == 30_207 && allIndices.OrderBy(i => i).SequenceEqual(Enumerable.Range(0, 30_207)),
            "Wideband hops must cover every channel of overlapping presets exactly once per range.");
        var noaaIndices = hops.Where(h => (int)h.GetType().GetProperty("RangeIndex")!.GetValue(h)! == 0)
            .SelectMany(h => (int[])h.GetType().GetProperty("Channels")!.GetValue(h)!).ToArray();
        Check(noaaIndices.Length == 7 && noaaIndices.All(i => scanner.ChannelHz[i] >= 162_400_000 && scanner.ChannelHz[i] <= 162_550_000),
            "The VHF weather exclusion must not remove channels from the separate NOAA range.");
        scanner.Stop();
    }

    private static void CheckHoldBehavior()
    {
        foreach (double mhz in new[] { 27d, 146d, 460d })
        foreach (var method in new[] { ScanMethod.WidebandFft, ScanMethod.TuneEachChannel })
        {
            using var pipeline = new ReceiverPipeline(2_400_000);
            var settings = new ScanSettings
            {
                StartMHz = mhz, StopMHz = mhz + 0.1, StepKHz = 25,
                Method = method, AutoThreshold = false, ThresholdDb = 8,
                Hold = HoldMode.UntilSignalDrops, HoldSeconds = 3
            };
            long now = 0;
            var constructor = typeof(SignalScanner).GetConstructor(PrivateInstance, null,
                new[] { typeof(ScanSettings), typeof(Action<uint>), typeof(Func<ReceiverPipeline>), typeof(Func<int>), typeof(Func<long>) }, null)!;
            var scanner = (SignalScanner)constructor.Invoke(new object[]
            {
                settings, (Action<uint>)(_ => { }), (Func<ReceiverPipeline?>)(() => pipeline),
                (Func<int>)(() => 2_400_000), (Func<long>)(() => now)
            });
            Check(scanner.Start(out string error), $"Scanner failed to start: {error}");
            Call(scanner, "Lock", 0, 20d);
            int releases = 0;
            scanner.SignalReleased += _ => releases++;
            var random = new Random(42);
            byte[] signal = new byte[8192];
            byte[] quiet = new byte[8192];
            for (int i = 0; i < signal.Length / 2; i++)
            {
                double phase = 2 * Math.PI * 2000 * i / 2_400_000;
                double ni = random.NextDouble() * 4 - 2;
                double nq = random.NextDouble() * 4 - 2;
                signal[2 * i] = (byte)Math.Round(127.5 + ni + 50 * Math.Cos(phase));
                signal[2 * i + 1] = (byte)Math.Round(127.5 + nq + 50 * Math.Sin(phase));
                quiet[2 * i] = (byte)Math.Round(127.5 + ni);
                quiet[2 * i + 1] = (byte)Math.Round(127.5 + nq);
            }
            SetField(pipeline, "_lastIqData", signal);
            foreach (long time in new long[] { 1000, 15000, 16000, 60000 })
            {
                now = time;
                Call(scanner, "MeasureLocked", pipeline, now);
                Check(scanner.State == ScanState.Locked && releases == 0,
                    $"{mhz} MHz {method}: a continuous signal must not be released after {time} ms.");
            }
            SetField(pipeline, "_lastIqData", quiet);
            Call(scanner, "MeasureLocked", pipeline, 62999L);
            Check(scanner.State == ScanState.Locked, "Signal drop must respect the hold delay.");
            Call(scanner, "MeasureLocked", pipeline, 63000L);
            Check(scanner.State == ScanState.Scanning && releases == 1, "Signal drop must release after the hold delay.");

            settings.Hold = HoldMode.FixedTime;
            settings.HoldSeconds = 3;
            Call(scanner, "Lock", 0, 20d);
            SetField(scanner, "_lockStartMs", 70000L);
            SetField(pipeline, "_lastIqData", signal);
            Call(scanner, "MeasureLocked", pipeline, 72999L);
            Check(scanner.State == ScanState.Locked, "Fixed-time hold must wait for its configured duration.");
            Call(scanner, "MeasureLocked", pipeline, 73000L);
            Check(scanner.State == ScanState.Scanning && releases == 2, "Fixed-time hold must release a continuous signal.");

            settings.Hold = HoldMode.UntilResumed;
            Call(scanner, "Lock", 0, 20d);
            Call(scanner, "MeasureLocked", pipeline, 200000L);
            Check(scanner.State == ScanState.Locked, "Manual hold must not release automatically.");
            scanner.Resume();
            Check(scanner.State == ScanState.Scanning && releases == 3, "Resume must release manual hold.");
        }
    }

    private static void CheckClipDeletion(Form1 form, RobotController robot, string directory)
    {
        var list = Field<ListView>(form, "_lstRobotClips");
        long AddClip(string name)
        {
            string path = Path.Combine(directory, name);
            File.WriteAllText(path, "clip audio");
            return robot.Store.InsertClip(new ClipResult(new ClipInfo(9, 146_520_000, "NFM", 10),
                path, DateTime.UtcNow, 2, 2, "released", false), null, 9);
        }
        static IEnumerable<Control> Descendants(Control parent) =>
            parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
        void Click(string text) => typeof(Button).GetMethod("OnClick", PrivateInstance)!
            .Invoke(Descendants(form).OfType<Button>().Single(b => b.Text == text), new object[] { EventArgs.Empty });
        ListViewItem Row(long id) => list.Items.Cast<ListViewItem>().Single(i => (long)i.Tag! == id);

        long first = AddClip("first.wav");
        long second = AddClip("second.wav");
        long other = AddClip("other.wav");
        long otherMarked = AddClip("other-marked.wav");
        Call(form, "RefreshRobotLists");
        Row(first).Selected = true;
        Row(second).Selected = true;
        var tabs = form.Controls.Find("tabsRobot", true).OfType<TabControl>().Single();
        tabs.SelectedIndex = 1;
        Call(form, "RefreshRobotLists");
        tabs.SelectedIndex = 0;
        Application.DoEvents();
        Check(list.SelectedItems.Count == 2, "Refresh must preserve multiple selected clips.");

        int confirmations = 0;
        typeof(Form1).GetField("_confirmClipDeletion", PrivateInstance)!.SetValue(form, (Func<string, bool>)(_ =>
        {
            confirmations++;
            return false;
        }));
        Click("Delete selected");
        Check(confirmations == 1 && File.Exists(Path.Combine(directory, "first.wav"))
            && File.Exists(Path.Combine(directory, "second.wav")),
            "Canceling multi-delete must leave both clips intact.");

        typeof(Form1).GetField("_confirmClipDeletion", PrivateInstance)!.SetValue(form, (Func<string, bool>)(_ =>
        {
            confirmations++;
            return true;
        }));
        Click("Delete selected");
        Check(confirmations == 2 && robot.Store.GetClip(first)!.Deleted && robot.Store.GetClip(second)!.Deleted
            && !File.Exists(Path.Combine(directory, "first.wav")) && !File.Exists(Path.Combine(directory, "second.wav"))
            && File.Exists(Path.Combine(directory, "other.wav")) && !robot.Store.GetClip(other)!.Deleted,
            "Multi-delete must remove only the selected recordings and mark their metadata deleted.");

        Row(other).Checked = true;
        Row(otherMarked).Checked = true;
        Call(form, "RefreshRobotLists");
        Check(Row(other).Checked && Row(otherMarked).Checked, "Marked clips must remain marked after a refresh.");
        Click("Delete marked");
        Check(confirmations == 3 && robot.Store.GetClip(other)!.Deleted && robot.Store.GetClip(otherMarked)!.Deleted
            && !File.Exists(Path.Combine(directory, "other.wav")) && !File.Exists(Path.Combine(directory, "other-marked.wav")),
            "Delete marked must confirm and remove all marked recordings.");

        long locked = AddClip("locked.wav");
        using (var stream = new FileStream(Path.Combine(directory, "locked.wav"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try
            {
                robot.DeleteClip(locked);
                throw new InvalidOperationException("Deleting an in-use clip must fail.");
            }
            catch (IOException) { }
            Check(!robot.Store.GetClip(locked)!.Deleted, "A failed file deletion must not hide the clip.");
        }
        robot.DeleteClip(locked);
        Check(robot.Store.GetClip(locked)!.Deleted && !File.Exists(Path.Combine(directory, "locked.wav")),
            "A failed file deletion must be retryable.");
    }

    private static void CheckDeleteAllClips(Form1 form, RobotController robot, string directory)
    {
        static IEnumerable<Control> Descendants(Control parent) =>
            parent.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
        var button = Descendants(form).OfType<Button>().Single(b => b.Text == "Delete all clips");
        var click = typeof(Button).GetMethod("OnClick", PrivateInstance)!;
        var ids = new List<long>();
        var paths = new List<string>();
        for (int i = 0; i < 105; i++)
        {
            string path = Path.Combine(directory, $"all-{i}.wav");
            File.WriteAllText(path, "clip audio");
            paths.Add(path);
            ids.Add(robot.Store.InsertClip(new ClipResult(new ClipInfo(i, 146_520_000, "NFM", 10),
                path, DateTime.UtcNow, 2, 2, "released", false), null, 9));
        }
        robot.Store.SetStar(ids[0], true);
        robot.Store.SetTranscript(ids[0], "retained history");
        robot.Store.ScheduleAiRetry(ids[1], 0, "ai-failed", DateTime.UtcNow);
        Call(form, "RefreshRobotLists");
        var list = Field<ListView>(form, "_lstRobotClips");
        Check(button.Enabled && list.Items.Count == 100
            && !list.Items.Cast<ListViewItem>().Any(item => (long)item.Tag! == ids[0]),
            "Delete all must be available even when older clips are outside the visible list.");

        int confirmations = 0;
        string prompt = "";
        var confirmation = typeof(Form1).GetField("_confirmClipDeletion", PrivateInstance)!;
        confirmation.SetValue(form, (Func<string, bool>)(message =>
        {
            confirmations++;
            prompt = message;
            return false;
        }));
        click.Invoke(button, new object[] { EventArgs.Empty });
        Check(confirmations == 1 && prompt.Contains("starred and queued")
            && paths.All(File.Exists) && ids.All(id => !robot.Store.GetClip(id)!.Deleted),
            "Canceling delete all must keep every recording, including older and starred clips.");
        string addedPath = Path.Combine(directory, "added-during-confirmation.wav");
        long addedId = 0;
        confirmation.SetValue(form, (Func<string, bool>)(_ =>
        {
            confirmations++;
            File.WriteAllText(addedPath, "new clip audio");
            addedId = robot.Store.InsertClip(new ClipResult(new ClipInfo(200, 146_520_000, "NFM", 10),
                addedPath, DateTime.UtcNow, 2, 2, "released", false), null, 9);
            return true;
        }));
        click.Invoke(button, new object[] { EventArgs.Empty });
        Check(confirmations == 2 && paths.All(path => !File.Exists(path))
            && ids.All(id => robot.Store.GetClip(id)!.Deleted)
            && robot.Store.GetClip(ids[0])!.Transcript == "retained history"
            && robot.Store.AllClipIds().SequenceEqual(new[] { addedId }) && File.Exists(addedPath)
            && list.Items.Count == 1 && button.Enabled,
            "Delete all must remove all clip files and log rows while retaining history.");
        robot.DeleteClip(addedId);
        Call(form, "RefreshRobotLists");
        Check(list.Items.Count == 0 && !button.Enabled, "Delete all must be disabled when the log is empty.");
    }

    private static void CheckStartupSettling()
    {
        using var pipeline = new ReceiverPipeline(2_400_000);
        var settings = new ScanSettings
        {
            StartMHz = 100, StopMHz = 100.2, StepKHz = 200,
            Method = ScanMethod.TuneEachChannel, SettleMs = 120, AutoThreshold = false, ThresholdDb = 8
        };
        long now = 0;
        var constructor = typeof(SignalScanner).GetConstructor(PrivateInstance, null,
            new[] { typeof(ScanSettings), typeof(Action<uint>), typeof(Func<ReceiverPipeline>), typeof(Func<int>), typeof(Func<long>) }, null)!;
        var scanner = (SignalScanner)constructor.Invoke(new object[]
        {
            settings, (Action<uint>)(_ => { }), (Func<ReceiverPipeline?>)(() => pipeline),
            (Func<int>)(() => 2_400_000), (Func<long>)(() => now)
        });
        int locks = 0;
        int quietMeasurements = 0;
        scanner.SignalLocked += (_, _) => locks++;
        scanner.QuietChannelMeasured += _ => quietMeasurements++;
        byte[] signal = new byte[8192];
        for (int i = 0; i < signal.Length / 2; i++)
        {
            double phase = -2 * Math.PI * 300_000 * i / 2_400_000;
            signal[2 * i] = (byte)Math.Round(127.5 + 80 * Math.Cos(phase));
            signal[2 * i + 1] = (byte)Math.Round(127.5 + 80 * Math.Sin(phase));
        }
        Check(scanner.Start(out string error), $"Scanner failed to start: {error}");
        Check(scanner.IsStartupSettling && scanner.State == ScanState.Scanning,
            "A new scan must enter the startup settling state.");
        PublishFresh(pipeline, signal);
        now = 119;
        scanner.Tick();
        Check(scanner.IsStartupSettling && scanner.State == ScanState.Scanning && locks == 0
            && quietMeasurements == 0 && scanner.Strength.All(double.IsNaN),
            "No detection or measurement may occur before the configured startup floor.");
        now = 120;
        scanner.Tick();
        Check(!scanner.IsStartupSettling && scanner.State == ScanState.Locked && locks == 1,
            "A strong signal must be detectable after the floor and a post-discard frame.");

        scanner.Resume();
        Check(!scanner.IsStartupSettling && scanner.State == ScanState.Scanning,
            "Resume must not restart the startup delay.");
        var noise = new byte[8192];
        new Random(23).NextBytes(noise);
        PublishFresh(pipeline, noise);
        now += 119;
        scanner.Tick();
        Check(scanner.CurrentHz == 100_300_000, "Resume must still respect the per-hop settling time.");
        now++;
        scanner.Tick();
        Check(scanner.CurrentHz == 100_500_000, "Resume must advance after the normal per-hop settling time.");

        Check(scanner.Start(out error) && !scanner.IsStartupSettling,
            "Replanning a running scan must not repeat the startup delay.");
        scanner.Stop();
        Check(!scanner.IsStartupSettling && scanner.State == ScanState.Idle,
            "Stopping must cancel startup settling.");
        Check(scanner.Start(out error) && scanner.IsStartupSettling,
            "Starting a new scan after stopping must reapply startup settling.");
        now += 50;
        Check(scanner.Start(out error) && scanner.IsStartupSettling,
            "Replanning during startup must wait for the new retune.");
        PublishFresh(pipeline, noise);
        now += 119;
        scanner.Tick();
        Check(scanner.IsStartupSettling, "Replanning must respect the new retune's minimum floor.");
        now++;
        scanner.Tick();
        Check(!scanner.IsStartupSettling, "Replanning proceeds after the new retune is ready.");
        scanner.Stop();
        settings.SettleMs = 1500;
        now = 0;
        Check(scanner.Start(out error), "Scanner should start with a longer per-hop settling time.");
        PublishFresh(pipeline, signal);
        now = 1499;
        scanner.Tick();
        Check(scanner.State == ScanState.Scanning, "Startup must not bypass a longer per-hop settling time.");
        now = 1500;
        scanner.Tick();
        Check(scanner.State == ScanState.Locked, "Detection should resume after the longer per-hop settling time.");
        scanner.Stop();
    }

    private static void CheckAutomaticRetryAndWatchdog()
    {
        using var pipeline = new ReceiverPipeline(2_400_000);
        var settings = new ScanSettings
        {
            StartMHz = 100, StopMHz = 100.02, StepKHz = 1.25,
            Method = ScanMethod.TuneEachChannel, AutoThreshold = false, ThresholdDb = 8
        };
        long now = 0;
        int tunes = 0, retries = 0, fatal = 0;
        var constructor = typeof(SignalScanner).GetConstructor(PrivateInstance, null,
            new[] { typeof(ScanSettings), typeof(Action<uint>), typeof(Func<ReceiverPipeline>), typeof(Func<int>), typeof(Func<long>) }, null)!;
        var scanner = (SignalScanner)constructor.Invoke(new object[] {
            settings, (Action<uint>)(_ => tunes++), (Func<ReceiverPipeline?>)(() => pipeline),
            (Func<int>)(() => 2_400_000), (Func<long>)(() => now) });
        scanner.StreamProblem += (_, isFatal) => { if (isFatal) fatal++; else retries++; };
        Check(scanner.Start(out string error), $"Scanner failed to start: {error}");
        Call(scanner, "Lock", 0, 20d);
        scanner.ResumeAfterAutomaticSkip();
        var retryAt = Field<long[]>(scanner, "_retryAfterMs");
        var armed = Field<bool[]>(scanner, "_armed");
        Check(retryAt[0] == 30_000 && retryAt[9] == 30_000 && retryAt[10] == 0 && armed.All(x => x),
            "Automatic skip temporarily cools the same carrier without disarming other channels.");

        byte[] signal = new byte[8192];
        for (int i = 0; i < signal.Length / 2; i++)
        {
            double phase = -2 * Math.PI * 300_000 * i / 2_400_000;
            signal[2 * i] = (byte)Math.Round(127.5 + 80 * Math.Cos(phase));
            signal[2 * i + 1] = (byte)Math.Round(127.5 + 80 * Math.Sin(phase));
        }
        SetField(pipeline, "_lastIqData", signal);
        now = 29_999;
        Call(scanner, "MeasureHop", pipeline);
        Check(scanner.State == ScanState.Scanning, "Automatic skip blocks a continuous carrier during cooldown.");
        SetField(scanner, "_hopIndex", 0);
        now = 30_000;
        SetField(pipeline, "_lastIqData", signal);
        Call(scanner, "MeasureHop", pipeline);
        Check(scanner.State == ScanState.Locked, "A continuous carrier is reconsidered when cooldown expires.");
        scanner.ResumeAfterAutomaticSkip();
        Check(Field<long[]>(scanner, "_retryAfterMs").Max() == 90_000,
            "A carrier skipped again waits twice as long.");
        scanner.Stop();

        now = 0;
        Check(scanner.Start(out error), "Scanner restarts for watchdog check.");
        now = 5_000; scanner.Tick();
        now = 10_000; scanner.Tick();
        Check(retries == 2 && fatal == 0, "Watchdog retries stalled streams.");
        SetField(pipeline, "_buffersProcessed", 1);
        now = 10_001; scanner.Tick();
        now = 15_001; scanner.Tick();
        now = 20_001; scanner.Tick();
        now = 25_001; scanner.Tick();
        Check(retries == 5 && fatal == 0 && scanner.State != ScanState.Idle,
            "Fresh buffers reset the watchdog recovery budget.");
        now = 30_001; scanner.Tick();
        Check(fatal == 1 && scanner.State == ScanState.Idle && tunes >= 7,
            "Watchdog reports and stops after three unsuccessful recovery attempts.");
    }

    private static void CheckRetuneGeneration()
    {
        using var pipeline = new ReceiverPipeline(2_400_000);
        var buffer = Field<ThreadSafeBuffer>(pipeline, "_usbBuffer");
        var queue = Field<System.Collections.Concurrent.ConcurrentQueue<(byte[] Data, int Generation)>>(buffer, "_bufferQueue");
        var gate = Field<object>(pipeline, "_retuneGate");
        int taps = 0;
        pipeline.AudioTap = (_, _) => Interlocked.Increment(ref taps);
        SetField(pipeline, "_dspRunning", true);
        var thread = new Thread(() => Call(pipeline, "DspLoop")) { IsBackground = true };
        lock (gate)
        {
            queue.Enqueue((Enumerable.Repeat((byte)128, 8192).ToArray(), 0));
            thread.Start();
            Check(SpinWait.SpinUntil(() => queue.IsEmpty, TimeSpan.FromSeconds(5)),
                "DSP dequeues the pre-retune buffer.");
            pipeline.FlushForRetune(true);
        }
        queue.Enqueue((Enumerable.Repeat((byte)129, 8192).ToArray(), 1));
        Check(SpinWait.SpinUntil(() => pipeline.BuffersProcessed == 1, TimeSpan.FromSeconds(5))
            && taps == 1 && pipeline.LastIqData![0] == 129,
            "An in-flight pre-retune buffer cannot reach the audio tap or replace fresh I/Q.");
        SetField(pipeline, "_dspRunning", false);
        Check(thread.Join(5000), "Test DSP thread stops.");
    }

    private static void SetField(object instance, string name, object value) =>
        instance.GetType().GetField(name, PrivateInstance)!.SetValue(instance, value);

    private static void PublishFresh(ReceiverPipeline pipeline, byte[] iq)
    {
        var buffer = Field<ThreadSafeBuffer>(pipeline, "_usbBuffer");
        int generation = Field<int>(buffer, "_generation");
        int discard = Field<int>(pipeline, "_discardAfterRetune");
        for (int i = 0; i <= discard; i++)
            Call(pipeline, "ProcessIqBlock", iq, generation);
    }

    private static void CheckPresetModes(Form1 form, CheckedPresetList presets, CheckBox auto, ScanSettings settings)
    {
        var pipeline = new ReceiverPipeline(2_400_000);
        typeof(Form1).GetField("_pipeline", PrivateInstance)!.SetValue(form, pipeline);
        try
        {
            var cases = new (int Index, DemodulationMode Mode)[]
            {
                (1, DemodulationMode.WideFm), (2, DemodulationMode.Am),
                (3, DemodulationMode.NarrowFm), (4, DemodulationMode.NarrowFm),
                (5, DemodulationMode.NarrowFm), (6, DemodulationMode.Am),
                (7, DemodulationMode.NarrowFm), (8, DemodulationMode.NarrowFm),
                (9, DemodulationMode.NarrowFm), (10, DemodulationMode.NarrowFm)
            };
            foreach (var (index, mode) in cases)
            {
                auto.Checked = true;
                presets.SetCheckedIndices(Array.Empty<int>());
                Field<RadioButton>(form, mode == DemodulationMode.Am ? "rdoDemodWideFm" : "rdoDemodAm").Checked = true;
                presets.SetCheckedIndices(new[] { index });
                Check(pipeline.Demodulator.Mode == mode, $"Preset {index} must apply {mode} to the demodulator immediately.");
                double start = settings.StartMHz;
                double stop = settings.StopMHz;
                settings.LogDetections = false;
                Call(form, "OnScanLocked", start * 1_000_000, 10d);
                Check(pipeline.Demodulator.Mode == mode, $"Preset {index} start must retain {mode} on lock.");
                Call(form, "OnScanLocked", stop * 1_000_000, 10d);
                var endpointMode = index == 6 ? DemodulationMode.Usb : mode;
                Check(pipeline.Demodulator.Mode == endpointMode, $"Preset {index} endpoint must use {endpointMode} on lock.");
                Call(form, "LoadScanSettingsToUi");
                Check(presets.PresetIndex == index, $"Preset {index} must survive a settings reload.");
                Call(form, "OnScanLocked", stop * 1_000_000, 10d);
                Check(pipeline.Demodulator.Mode == endpointMode, $"Restored preset {index} must use {endpointMode} on lock.");
            }

            auto.Checked = false;
            Field<RadioButton>(form, "rdoDemodAm").Checked = true;
            presets.SetCheckedIndices(new[] { 1 });
            Check(pipeline.Demodulator.Mode == DemodulationMode.Am && !auto.Checked,
                "Selecting a normal preset with automatic mode off must preserve manual demodulation.");
            Call(form, "OnScanLocked", 100_000_000d, 10d);
            Check(pipeline.Demodulator.Mode == DemodulationMode.Am,
                "Automatic mode off must preserve the manual mode when a signal locks.");

            presets.SetCheckedIndices(Array.Empty<int>());
            auto.Checked = true;
            Call(form, "OnScanLocked", 100_000_000d, 10d);
            Check(pipeline.Demodulator.Mode == DemodulationMode.WideFm, "Custom FM broadcast channels must use wide FM.");
            Call(form, "OnScanLocked", 120_000_000d, 10d);
            Check(pipeline.Demodulator.Mode == DemodulationMode.Am, "Custom airband channels must use AM.");
            Call(form, "OnScanLocked", 145_000_000d, 10d);
            Check(pipeline.Demodulator.Mode == DemodulationMode.NarrowFm, "Custom 2 m channels must use narrow FM.");
            Call(form, "OnScanLocked", 300_000_000d, 10d);
            Check(pipeline.Demodulator.Mode == DemodulationMode.NarrowFm,
                "Unknown custom bands must preserve the current mode rather than guess.");
        }
        finally
        {
            typeof(Form1).GetField("_pipeline", PrivateInstance)!.SetValue(form, null);
            pipeline.Dispose();
        }
    }

    private static void CheckCbPlan(Form1 form, CheckedPresetList presets, CheckBox auto, ScanSettings settings)
            {
                string[] labels =
                {
                    "1", "2", "3", "3A", "4", "5", "6", "7", "7A", "8",
                    "9", "10", "11", "11A", "12", "13", "14", "15", "15A", "16",
                    "17", "18", "19", "19A", "20", "21", "22", "24", "25", "23",
                    "26", "27", "28", "29", "30", "31", "32", "33", "34", "35",
                    "36", "37", "38", "39", "40"
                };
                string[] suffixes = { "LL", "L", "", "H", "HH" };
                Check(settings.StartMHz == 26.065 && settings.StopMHz == 28.305 && settings.StepKHz == 10,
                    "CB preset must select the extended range.");
                Check(CbChannels.Channels.Count == 225, "The extended CB plan must contain 225 channels.");
                using var pipeline = new ReceiverPipeline(2_400_000);
                foreach (var method in new[] { ScanMethod.WidebandFft, ScanMethod.TuneEachChannel })
                {
                    settings.Method = method;
                    var scanner = new SignalScanner(settings, _ => { }, () => pipeline, () => 2_400_000);
                    Check(scanner.Start(out string error), $"{method}: CB scan failed to start: {error}");
                    Check(scanner.ChannelHz.Count == 225, $"{method}: incorrect CB channel count.");
                    var hops = (System.Collections.IEnumerable)scanner.GetType().GetField("_hops", PrivateInstance)!.GetValue(scanner)!;
                    var indices = new List<int>();
                    foreach (var hop in hops)
                        indices.AddRange((int[])hop.GetType().GetProperty("Channels")!.GetValue(hop)!);
                    Check(indices.SequenceEqual(Enumerable.Range(0, 225)), $"{method}: hops must cover every CB channel exactly once.");
                    scanner.Stop();
                }

                typeof(Form1).GetField("_pipeline", PrivateInstance)!.SetValue(form, pipeline);
                try
                {
                    settings.LogDetections = true;
                    auto.Checked = true;
                    Field<RadioButton>(form, "rdoDemodWideFm").Checked = true;
                    var log = Field<ListView>(form, "_lstLog");
                    for (int i = 0; i < 225; i++)
                    {
                        int bank = i / 45;
                        int slot = i % 45;
                        int hz = 26_065_000 + i * 10_000;
                        var expectedMode = bank switch
                        {
                            1 or 2 when slot >= 40 => DemodulationMode.Lsb,
                            3 => DemodulationMode.Usb,
                            4 when slot >= 14 => DemodulationMode.Usb,
                            _ => DemodulationMode.Am
                        };
                        var channel = CbChannels.Channels[i];
                        Check(channel.FrequencyHz == hz && channel.Label == labels[slot] + suffixes[bank] && channel.Mode == expectedMode,
                            $"Incorrect CB channel at index {i}.");
                        Check(CbChannels.TryGetChannel(hz, out var found) && found == channel,
                            $"CB channel lookup failed for {hz} Hz.");
                        Call(form, "OnScanLocked", (double)hz, 15d);
                        Check(pipeline.Demodulator.Mode == expectedMode && log.Items[0].SubItems[4].Text == channel.Label,
                            $"Lock on CB {channel.Label} must select {expectedMode} and log the label.");
                    }
                    Check(!CbChannels.TryGetChannel(26_065_001, out _) && !CbChannels.TryGetChannel(28_315_000, out _),
                        "Off-grid and out-of-range CB frequencies must not map to a channel.");
                    Check(CbChannels.TryGetChannel(27_555_000, out var calling) && calling.Label == "12H" && calling.Mode == DemodulationMode.Usb,
                        "27.555 MHz must be 12H USB.");

                    auto.Checked = false;
                    Field<RadioButton>(form, "rdoDemodAm").Checked = true;
                    Call(form, "OnScanLocked", 27_555_000d, 15d);
                    Check(pipeline.Demodulator.Mode == DemodulationMode.Am, "CB manual mode must not be overridden on lock.");

                    settings.StartMHz = 26.965;
                    settings.StopMHz = 27.405;
                    settings.StepKHz = 10;
                    settings.PresetName = "CB US standard 40 channels (AM)";
                    settings.UseCbChannels = true;
                    Call(form, "LoadScanSettingsToUi");
                    Check(presets.PresetIndex == 6 && settings.StartMHz == 26.065 && settings.StopMHz == 28.305,
                        "Saved legacy CB settings must migrate to the extended plan.");
                    Check(!auto.Checked, "Migration must preserve the manual-mode preference.");
                }
                finally
                {
                    settings.LogDetections = false;
                    typeof(Form1).GetField("_pipeline", PrivateInstance)!.SetValue(form, null);
                }
            }

    private static void CheckPreset(Form1 form, CheckedPresetList presets, ScanSettings settings, RadioButton nfm,
        string name, double start, double stop, double step, int count)
    {
        int index = Enumerable.Range(0, presets.Items.Count)
            .Single(i => presets.Items[i]!.ToString()!.StartsWith(name));
        presets.SetCheckedIndices(new[] { index });
        Check(settings.StartMHz == start && settings.StopMHz == stop && settings.StepKHz == step,
            $"{name}: incorrect range or step.");
        Check(settings.AutoSelectMode && nfm.Checked && !settings.UseCbChannels,
            $"{name}: incorrect mode or channel plan.");

        var channels = BuildChannels(settings);
        Check(channels.Count == count && channels[0] == start * 1_000_000 && channels[^1] == stop * 1_000_000,
            $"{name}: incorrect channel count or endpoints.");
        Check(channels[1] - channels[0] == step * 1_000, $"{name}: incorrect channel spacing.");
    }

    private static IReadOnlyList<double> BuildChannels(ScanSettings settings)
    {
        var scanner = new SignalScanner(settings, _ => { }, () => null, () => 2_400_000);
        Call(scanner, "BuildPlan");
        return scanner.ChannelHz;
    }

    private static void CheckWeatherExclusion(ScanSettings settings)
    {
        var originalMethod = settings.Method;
        try
        {
            foreach (var method in new[] { ScanMethod.WidebandFft, ScanMethod.TuneEachChannel })
            {
                settings.Method = method;
                var scanner = new SignalScanner(settings, _ => { }, () => null, () => 2_400_000);
                Call(scanner, "BuildPlan");
                var channels = scanner.ChannelHz;
                Check(!channels.Any(hz => hz >= 162_350_000 && hz <= 162_600_000),
                    $"{method}: weather frequencies or guard channels were not excluded.");
                Check(!channels.Contains(162_392_500), $"{method}: reported weather interference frequency must be excluded.");
                Check(!channels.Contains(162_386_250), $"{method}: reported 162.3863 MHz interference frequency must be excluded.");
                Check(channels.Contains(162_348_750) && channels.Contains(162_601_250),
                    $"{method}: neighboring channels should remain available.");
                Check(channels.Count == 30_200, $"{method}: incorrect VHF channel count.");
                var hops = (System.Collections.IEnumerable)scanner.GetType()
                    .GetField("_hops", PrivateInstance)!.GetValue(scanner)!;
                var plannedIndices = new List<int>();
                foreach (var hop in hops)
                    plannedIndices.AddRange((int[])hop.GetType().GetProperty("Channels")!.GetValue(hop)!);
                Check(plannedIndices.SequenceEqual(Enumerable.Range(0, channels.Count)),
                    $"{method}: scan hops must cover every remaining channel exactly once.");
            }
        }
        finally
        {
            settings.Method = originalMethod;
        }
    }

    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, PrivateInstance)!.GetValue(instance)!;

    private static void Call(object instance, string method, params object[] arguments) =>
        instance.GetType().GetMethod(method, PrivateInstance)!.Invoke(instance, arguments);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
