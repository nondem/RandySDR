// Form1 - signal scanner panel: UI is built in code (no designer entries) and drives SignalScanner.
namespace RandySDR
{
    public partial class Form1
    {
        private readonly ScanSettings _scanSettings = ScanSettings.Load();
        private SignalScanner? _scanner;
        private readonly System.Windows.Forms.Timer _scanTimer = new() { Interval = 25 };
        private bool _scanMuted; // true while hopping between channels so the user does not hear static
        private bool _robotScanActive;
        private bool _loadingScanUi;
        private string? _scanRangeError;
        private decimal _scanOriginalMHz;

        private ScanDetectionLog? _scanLog;

        private CheckedPresetList _lstPresets = null!;
        private ComboBox _cmbMethod = null!, _cmbHold = null!;
        private NumericUpDown _numStart = null!, _numStop = null!, _numStep = null!, _numHold = null!, _numSettle = null!;
        private NumericUpDown _numDiscardBuffers = null!, _numPathSettle = null!;
        private TrackBar _trackThreshold = null!;
        private Label _lblThreshold = null!, _lblScanStatus = null!;
        private CheckBox _chkAutoMode = null!, _chkLog = null!, _chkAutoThreshold = null!;
        private NumericUpDown _numAutoTrim = null!;
        private Button _btnScanToggle = null!, _btnRobotScan = null!, _btnResume = null!, _btnLockout = null!;
        private ScanGraph _scanGraph = null!;
        private ListView _lstLog = null!;
        private ListBox _lstLockouts = null!;

        private const int CbPresetIndex = 6;
        private const int LawEnforcementVhfPresetIndex = 9;
        private const int LawEnforcementUhfPresetIndex = 10;
        private static readonly (string Name, double Start, double Stop, double Step, DemodulationMode? Mode)[] ScanPresets =
        {
            ("Custom", 0, 0, 0, null),
            ("FM broadcast 88.1-107.9 / 200 kHz", 88.1, 107.9, 200, DemodulationMode.WideFm),
            ("Airband 118-137 / 25 kHz", 118, 137, 25, DemodulationMode.Am),
            ("NOAA weather 162.400-162.550 / 25 kHz", 162.4, 162.55, 25, DemodulationMode.NarrowFm),
            (ScanSettings.MarineVhfPresetName, 156, 162.4, 25, DemodulationMode.NarrowFm),
            ("2 m ham 144-148 / 5 kHz", 144, 148, 5, DemodulationMode.NarrowFm),
            ("CB extended 225 channels", 26.065, 28.305, 10, DemodulationMode.Am),
            ("70 cm ham 430-450 / 5 kHz", 430, 450, 5, DemodulationMode.NarrowFm),
            ("FRS/GMRS 462.550-467.725 / 12.5 kHz", 462.55, 467.725, 12.5, DemodulationMode.NarrowFm),
            (ScanSettings.LawEnforcementVhfPresetName, 136, 174, 1.25, DemodulationMode.NarrowFm),
            ("Law Enforcement UHF 450-470 MHz", 450, 470, 6.25, DemodulationMode.NarrowFm),
        };

        private void BuildScannerPanel()
        {
            _lstPresets = new CheckedPresetList { Margin = new Padding(0, 0, 0, 4), HorizontalScrollbar = true };
            _lstPresets.Items.AddRange(ScanPresets.Select(p => p.Name).ToArray());
            _lstPresets.FitItems();
            new ToolTip().SetToolTip(_lstPresets, "Law Enforcement VHF excludes NOAA weather frequencies (162.400-162.550 MHz) and a 50 kHz guard on each side.");
            BuildSquelchLinkControls();
            _numStart = NewNumeric(3, 0.5m, 1766m, 0.1m);
            _numStop = NewNumeric(3, 0.5m, 1766m, 0.1m);
            _numStep = NewNumeric(2, 1m, 5000m, 5m);
            new ToolTip().SetToolTip(_numStep, "CB uses five labeled 45-channel banks including Alpha channels; other presets use a regular frequency grid.");
            _cmbMethod = NewCombo(new[] { "Wideband FFT (fast)", "Tune each channel (slow)" }, 220);
            _cmbHold = NewCombo(new[] { "Stay until signal drops", "Stay until I press Resume", "Stay for fixed time" }, 200);
            _lblThreshold = new Label { AutoSize = true, Margin = new Padding(0, 2, 0, 2) };
            _chkAutoThreshold = new CheckBox { Text = "Auto-detect threshold", AutoSize = true, Margin = new Padding(0, 0, 8, 0) };
            _numAutoTrim = NewNumeric(0, -10m, 15m, 1m);
            var thresholdTip = new ToolTip();
            thresholdTip.SetToolTip(_chkAutoThreshold, "Learns the threshold from the measured noise while scanning. Uncheck to set it manually with the slider.");
            thresholdTip.SetToolTip(_numAutoTrim, "Nudges the automatic threshold. Negative = more sensitive, positive = fewer false detections.");
            _trackThreshold = new TrackBar { Dock = DockStyle.Fill, AutoSize = false, Height = 32, Minimum = 3, Maximum = 40, TickFrequency = 3, Value = 8, Margin = new Padding(0, 0, 0, 0) };
            _numHold = new NumericUpDown 
            { 
                DecimalPlaces = 1, 
                Minimum = 0.5m, 
                Maximum = 120m, 
                Increment = 0.5m, 
                Margin = new Padding(0, 0, 20, 0),
                Width = 80,
                Dock = DockStyle.None
            };
            var holdTip = new ToolTip();
            holdTip.SetToolTip(_numHold, "In 'Stay until signal drops' mode, wait this long after the signal drops before resuming. In fixed-time mode, stay for this long regardless of signal.");
            _numSettle = new NumericUpDown 
            { 
                DecimalPlaces = 0, 
                Minimum = 40m, 
                Maximum = 1000m, 
                Increment = 10m, 
                Margin = new Padding(0, 0, 0, 0),
                Width = 120,
                Dock = DockStyle.None
            };
            _numDiscardBuffers = NewNumeric(0, 0m, 16m, 1m);
            _numPathSettle = NewNumeric(0, 0m, 2000m, 10m);
            var settleTip = new ToolTip();
            settleTip.SetToolTip(_numSettle, "Minimum wait after tuning; a fresh frame is also required.");
            settleTip.SetToolTip(_numDiscardBuffers, "Post-retune I/Q buffers discarded before audio or spectrum processing.");
            settleTip.SetToolTip(_numPathSettle, "Additional minimum wait for V4 HF boundary or gain, AGC, or sampling-path changes.");
            _chkAutoMode = new CheckBox { Text = "Auto-select mode by band", AutoSize = true, Margin = new Padding(0, 2, 16, 2) };
            _chkLog = new CheckBox { Text = "Log detections", AutoSize = true, Margin = new Padding(0, 2, 0, 2) };
            var checks = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = true, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(3, 2, 3, 0) };
            checks.Controls.Add(_chkAutoMode);
            checks.Controls.Add(_chkLog);

            _btnScanToggle = NewButton("Start normal scan");
            _btnRobotScan = NewButton("Start robot scan");
            _btnResume = NewButton("Resume");
            _btnLockout = NewButton("Lock out signal");
            _lblScanStatus = new Label
            {
                Text = "Idle", ForeColor = Color.Silver, Dock = DockStyle.Fill, AutoSize = false,
                Font = new Font("Segoe UI Semibold", 10.5f), TextAlign = ContentAlignment.MiddleLeft,
                MinimumSize = new Size(0, 48 * DeviceDpi / 96), Margin = new Padding(3, 4, 3, 4)
            };
            _scanGraph = new ScanGraph { Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 6), MinimumSize = new Size(300, 260) };

            _lstLog = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, Margin = new Padding(0, 4, 0, 4) };
            _lstLog.Columns.Add("Time", 110);
            _lstLog.Columns.Add("MHz", 130);
            _lstLog.Columns.Add("dB", 90);
            _lstLog.Columns.Add("Mode", 200);
            _lstLog.Columns.Add("Channel", 100);
            var btnClearLog = NewButton("Clear log");
            var btnSaveLog = NewButton("Save CSV...");

            _lstLockouts = new ListBox { Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 4), IntegralHeight = false };
            var btnRemoveLockout = NewButton("Remove selected");
            var btnClearLockouts = NewButton("Clear all");

            _cardScanManager = AddScanCard("Scan Manager", Stack(
                EqualColumns(2, _btnScanToggle, _btnRobotScan, _btnResume, _btnLockout),
                _lblScanStatus,
                CaptionedField("Scan method", _cmbMethod),
                EqualColumns(3, CaptionedField("Start (MHz)", _numStart), CaptionedField("Stop (MHz)", _numStop),
                    CaptionedField("Step (kHz)", _numStep)),
                CaptionedField("Band presets", _lstPresets)));
            _cardDetect = AddScanCard("Detection", Stack(
                OptionRow(_chkAutoThreshold, "Auto trim (dB)", _numAutoTrim),
                Stack(_lblThreshold, _trackThreshold),
                OptionRow(_chkLinkSquelch, "Squelch offset (dB)", _numSquelchOffset),
                _lblSquelchLinkStatus));
            _cardBehave = AddScanCard("Behaviour", Stack(
                CaptionedField("When a signal is found", _cmbHold),
                EqualColumns(2, CaptionedField("Hold / drop time (s)", _numHold), CaptionedField("Settle time (ms)", _numSettle),
                    CaptionedField("Discard I/Q buffers", _numDiscardBuffers), CaptionedField("Path-change extra (ms)", _numPathSettle)),
                checks));
            _cardGraph = AddScanCard("Activity Graph", _scanGraph, 50);
            _cardLog = AddScanCard("Detection Log", ListSection(null, _lstLog, btnClearLog, btnSaveLog), 25);
            _cardLock = AddScanCard("Manual Lockouts", ListSection("Added with 'Lock out signal'", _lstLockouts, btnRemoveLockout, btnClearLockouts), 25);
            BuildRobotCard();

            LoadScanSettingsToUi();

            _lstPresets.CheckedPresetsChanged += PresetChanged;
            foreach (var n in new[] { _numStart, _numStop, _numStep })
                n.ValueChanged += (_, _) =>
                {
                    if (!_loadingScanUi && _lstPresets.PresetIndex != 0) _lstPresets.SetCheckedIndices(Array.Empty<int>());
                    ReadScanSettingsFromUi();
                };
            foreach (var n in new[] { _numHold, _numSettle, _numDiscardBuffers, _numPathSettle })
                n.ValueChanged += (_, _) => ReadScanSettingsFromUi();
            _cmbMethod.SelectedIndexChanged += (_, _) => ReadScanSettingsFromUi();
            _cmbHold.SelectedIndexChanged += (_, _) => ReadScanSettingsFromUi();
            _trackThreshold.ValueChanged += (_, _) => ReadScanSettingsFromUi();
            _chkAutoMode.CheckedChanged += (_, _) =>
            {
                if (_loadingScanUi) return;
                ReadScanSettingsFromUi();
                if (_chkAutoMode.Checked && _scanner is { State: not ScanState.Idle } scanner)
                    SelectModeForBand((scanner.State == ScanState.Locked ? scanner.LockedHz : scanner.CurrentRange!.StartMHz * 1e6) / 1e6);
            };
            _chkLog.CheckedChanged += (_, _) => ReadScanSettingsFromUi();
            _chkAutoThreshold.CheckedChanged += (_, _) => ReadScanSettingsFromUi();
            _numAutoTrim.ValueChanged += (_, _) => ReadScanSettingsFromUi();

            _btnScanToggle.Click += (_, _) => ToggleScan(false);
            _btnRobotScan.Click += (_, _) => ToggleScan(true);
            _btnResume.Click += (_, _) => _scanner?.Resume();
            _btnLockout.Click += (_, _) => LockOutCurrent();
            btnClearLog.Text = "Clear view";
            btnClearLog.Click += (_, _) => { _lstLog.Items.Clear(); UpdateCardStates(); };
            btnSaveLog.Click += (_, _) => SaveScanLog();
            btnRemoveLockout.Click += (_, _) => RemoveSelectedLockout();
            btnClearLockouts.Click += (_, _) => { _scanSettings.LockoutsMHz.Clear(); RefreshLockoutList(); };

            // Optimize: Reduce timer interval from 25ms to 20ms for better responsiveness
            // while maintaining performance
            _scanTimer.Interval = 20;
            _scanTimer.Tick += (_, _) => _scanner?.Tick();
            UpdateScanUi();
        }

        private CardGroupBox _cardScanManager = null!, _cardDetect = null!, _cardBehave = null!,
            _cardGraph = null!, _cardLog = null!, _cardLock = null!;

        private CardGroupBox AddScanCard(string title, Control content, float weight = 0)
        {
            var card = new CardGroupBox
            {
                Text = title,
                Padding = new Padding(10, 10, 10, 8),
            };
            content.Dock = DockStyle.Fill;
            card.Controls.Add(content);
            int height = weight > 0
                ? (title == "Activity Graph" ? 320 : title == "Scan Robot" ? 560 : 220)
                : content.GetPreferredSize(new Size(500, 0)).Height + card.HeaderHeight + card.Padding.Vertical;
            AddWorkspaceCard(card, "scan-" + title.ToLowerInvariant().Replace(' ', '-'), height);
            return card;
        }

        /// <summary>Vertical stack of rows that sizes to its content.</summary>
        private static TableLayoutPanel Stack(params Control[] rows)
        {
            var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, RowCount = rows.Length, Margin = Padding.Empty };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (var r in rows)
            {
                t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                r.Dock = DockStyle.Fill;
                t.Controls.Add(r);
            }
            return t;
        }

        /// <summary>Grid whose equal-width cells keep rows of controls aligned and symmetrical.</summary>
        private static TableLayoutPanel EqualColumns(int columns, params Control[] cells)
        {
            var t = new TableLayoutPanel
            {
                AutoSize = true, ColumnCount = columns, RowCount = (cells.Length + columns - 1) / columns, Margin = Padding.Empty
            };
            for (int i = 0; i < columns; i++) t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / columns));
            for (int i = 0; i < t.RowCount; i++) t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            for (int i = 0; i < cells.Length; i++)
            {
                cells[i].Dock = DockStyle.Fill;
                if (cells[i] is Button button)
                {
                    button.AutoSize = false;
                    button.Height = 34 * button.DeviceDpi / 96;
                    button.Margin = new Padding(3);
                }
                t.Controls.Add(cells[i], i % columns, i / columns);
            }
            return t;
        }

        /// <summary>Caption above a control that fills the available width.</summary>
        private static TableLayoutPanel CaptionedField(string caption, Control control)
        {
            control.Margin = new Padding(3, 0, 3, 4);
            return Stack(new Label { Text = caption, AutoSize = true, Margin = new Padding(3, 2, 3, 2) }, control);
        }

        private static ComboBox NewCombo(string[] items, int width = 180)
        {
            var c = new ComboBox 
            { 
                DropDownStyle = ComboBoxStyle.DropDownList, 
                Margin = new Padding(0, 0, 5, 0),
                Width = width
            };
            c.Items.AddRange(items);
            return c;
        }

        private static NumericUpDown NewNumeric(int decimals, decimal min, decimal max, decimal inc, int width = 120) =>
            new() 
            { 
                DecimalPlaces = decimals, 
                Minimum = min, 
                Maximum = max, 
                Increment = inc, 
                Margin = new Padding(0, 0, 5, 0),
                Width = width,
                Dock = DockStyle.None
            };

        private static Button NewButton(string text) =>
            new() { Text = text, AutoSize = true, MinimumSize = new Size(0, 32), Margin = new Padding(0, 2, 8, 2) };

        private static FlowLayoutPanel CompactRow(params Control[] controls)
        {
            var row = new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Dock = DockStyle.Fill, WrapContents = true, Margin = Padding.Empty
            };
            foreach (var control in controls)
            {
                control.Dock = DockStyle.None;
                control.Anchor = AnchorStyles.Left;
                row.Controls.Add(control);
            }
            return row;
        }

        /// <summary>Keeps each caption with its field, wrapping whole fields on narrow cards.</summary>
        private static FlowLayoutPanel FieldRow(params (object? Caption, Control Control)[] fields)
        {
            var row = CompactRow();
            foreach (var field in fields)
            {
                var caption = field.Caption switch
                {
                    Label l => l,
                    string s => new Label { Text = s, AutoSize = true, Margin = new Padding(0, 2, 3, 2) },
                    _ => null
                };
                var column = new TableLayoutPanel
                {
                    AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 0, 8, 4)
                };
                column.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                column.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                column.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                if (caption != null) column.Controls.Add(caption, 0, 0);
                field.Control.Dock = DockStyle.None;
                field.Control.Margin = new Padding(0, 0, 0, 4);
                column.Controls.Add(field.Control, 0, 1);
                row.Controls.Add(column);
            }
            return row;
        }

        private static FlowLayoutPanel OptionRow(CheckBox option, string caption, NumericUpDown value)
        {
            value.Width = 70;
            var label = new Label { Text = caption, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 8, 0) };
            value.Margin = Padding.Empty;
            var field = CompactRow(label, value);
            field.Dock = DockStyle.None;
            field.WrapContents = false;
            field.Margin = new Padding(0, 0, 0, 4);
            return CompactRow(option, field);
        }

        private static FlowLayoutPanel ButtonRow(params Button[] buttons) => CompactRow(buttons);

        /// <summary>Caption, a stretching list, and a row of buttons underneath.</summary>
        private static TableLayoutPanel ListSection(string? caption, Control list, params Button[] buttons)
        {
            var t = new TableLayoutPanel { ColumnCount = 1, RowCount = 3, Margin = new Padding(0, 6, 0, 0) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            t.Controls.Add(new Label { Text = caption ?? "", AutoSize = caption != null, Height = 0, Font = new Font("Segoe UI", 9f) }, 0, 0);
            t.Controls.Add(list, 0, 1);
            var row = ButtonRow(buttons);
            row.Dock = DockStyle.Fill;
            t.Controls.Add(row, 0, 2);
            return t;
        }

        private void LoadScanSettingsToUi()
        {
            _loadingScanUi = true;
            var s = _scanSettings;
            if (s.UseCbChannels && s.StartMHz == 26.965 && s.StopMHz == 27.405 && s.StepKHz == 10)
            {
                s.StartMHz = CbChannels.StartHz / 1e6;
                s.StopMHz = CbChannels.StopHz / 1e6;
                s.PresetName = ScanPresets[CbPresetIndex].Name;
            }
            _numStart.Value = Math.Clamp((decimal)s.StartMHz, _numStart.Minimum, _numStart.Maximum);
            _numStop.Value = Math.Clamp((decimal)s.StopMHz, _numStop.Minimum, _numStop.Maximum);
            _numStep.Value = Math.Clamp((decimal)s.StepKHz, _numStep.Minimum, _numStep.Maximum);
            _cmbMethod.SelectedIndex = (int)s.Method;
            _cmbHold.SelectedIndex = (int)s.Hold;
            _trackThreshold.Value = Math.Clamp(s.ThresholdDb, _trackThreshold.Minimum, _trackThreshold.Maximum);
            _numHold.Value = Math.Clamp((decimal)s.HoldSeconds, _numHold.Minimum, _numHold.Maximum);
            _numSettle.Value = Math.Clamp(s.SettleMs, (int)_numSettle.Minimum, (int)_numSettle.Maximum);
            _numDiscardBuffers.Value = Math.Clamp(s.PostRetuneDiscardBuffers, (int)_numDiscardBuffers.Minimum, (int)_numDiscardBuffers.Maximum);
            _numPathSettle.Value = Math.Clamp(s.PathChangeExtraSettleMs, (int)_numPathSettle.Minimum, (int)_numPathSettle.Maximum);
            _chkAutoMode.Checked = s.AutoSelectMode;
            _chkLog.Checked = s.LogDetections;
            _chkAutoThreshold.Checked = s.AutoThreshold;
            _numAutoTrim.Value = Math.Clamp(s.AutoTrimDb, (int)_numAutoTrim.Minimum, (int)_numAutoTrim.Maximum);
            _numSquelchOffset.Value = Math.Clamp(s.SquelchOffsetDb, (int)_numSquelchOffset.Minimum, (int)_numSquelchOffset.Maximum);
            _chkLinkSquelch.Checked = s.LinkSquelch;
            int presetIndex = Array.FindIndex(ScanPresets, p => p.Name == s.PresetName
                && p.Start == s.StartMHz && p.Stop == s.StopMHz && p.Step == s.StepKHz);
            var savedIndices = (s.PresetNames ?? new List<string>())
                .Select(name => Array.FindIndex(ScanPresets, p => p.Name == name))
                .Where(i => i > 0).Distinct().ToArray();
            _lstPresets.SetCheckedIndices(savedIndices.Length > 1
                ? savedIndices : new[] { s.UseCbChannels ? CbPresetIndex : Math.Max(0, presetIndex) });
            _loadingScanUi = false;
            RefreshLockoutList();
            RefreshThresholdLabel();
        }

        private void ReadScanSettingsFromUi()
        {
            if (_loadingScanUi) return;
            var s = _scanSettings;
            double start = (double)_numStart.Value;
            double stop = (double)_numStop.Value;
            double step = (double)_numStep.Value;
            bool useCb = _lstPresets.PresetIndex == CbPresetIndex;
            string? preset = _lstPresets.PresetIndex > 0
                ? ScanPresets[_lstPresets.PresetIndex].Name : null;
            var presetNames = _lstPresets.CheckedPresetIndices.Count > 1
                ? _lstPresets.CheckedPresetIndices.Select(i => ScanPresets[i].Name).ToList() : new List<string>();
            var method = (ScanMethod)Math.Max(0, _cmbMethod.SelectedIndex);
            bool running = _scanner is { State: not ScanState.Idle };
            bool changed = s.StartMHz != start || s.StopMHz != stop || s.StepKHz != step
                || s.UseCbChannels != useCb || s.PresetName != preset || s.Method != method
                || !(s.PresetNames ?? new List<string>()).SequenceEqual(presetNames);
            _scanRangeError = running && (stop <= start || step <= 0)
                ? "Range not applied: stop must be above start."
                : null;
            if (_scanRangeError == null)
            {
                s.StartMHz = start;
                s.StopMHz = stop;
                s.StepKHz = step;
                s.UseCbChannels = useCb;
                s.PresetName = preset;
                s.PresetNames = presetNames;
                s.Method = method;
            }
            s.Hold = (HoldMode)Math.Max(0, _cmbHold.SelectedIndex);
            // The manual value is only written when auto is off, so auto mode never overwrites it.
            if (!_chkAutoThreshold.Checked) s.ThresholdDb = _trackThreshold.Value;
            s.AutoThreshold = _chkAutoThreshold.Checked;
            s.AutoTrimDb = (int)_numAutoTrim.Value;
            s.HoldSeconds = (double)_numHold.Value;
            s.SettleMs = (int)_numSettle.Value;
            s.PostRetuneDiscardBuffers = (int)_numDiscardBuffers.Value;
            s.PathChangeExtraSettleMs = (int)_numPathSettle.Value;
            s.AutoSelectMode = _chkAutoMode.Checked;
            s.LogDetections = _chkLog.Checked;
            s.LinkSquelch = _chkLinkSquelch.Checked;
            s.SquelchOffsetDb = (int)_numSquelchOffset.Value;
            RefreshThresholdLabel();
            _numHold.Enabled = s.Hold != HoldMode.UntilResumed;
            if (running && changed && _scanRangeError == null)
            {
                if (_robotScanActive && _scanner!.State == ScanState.Locked)
                    _robot?.EndRecording("scan-replanned");
                if (!_scanner!.Start(out string error, SelectedScanRanges()))
                {
                    StopScan();
                    MessageBox.Show(error, "Scanner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                _noiseFloorDb = float.NaN;
                ApplyLinkedSquelch();
                if (s.AutoSelectMode) SelectModeForBand(_scanner.CurrentRange!.StartMHz);
            }
            if (running) UpdateScanUi();
        }

        private void RefreshThresholdLabel()
        {
            bool auto = _chkAutoThreshold.Checked;
            _trackThreshold.Enabled = !auto;
            _numAutoTrim.Enabled = auto;
            double eff = EffectiveThresholdDb;
            bool learned = auto && _scanner != null && _scanner.AutoActive;
            _lblThreshold.Text = !auto
                ? $"Detection threshold: {_trackThreshold.Value} dB above noise floor (manual)"
                : learned
                    ? $"Detection threshold: AUTO {eff:F1} dB (learned from the noise)"
                    : $"Detection threshold: AUTO (learning when the scan starts; {_trackThreshold.Value} dB until then)";
            _scanGraph.ThresholdDb = eff;
            ApplyLinkedSquelch();
        }

        private double EffectiveThresholdDb =>
            _chkAutoThreshold.Checked && _scanner != null && _scanner.AutoActive
                ? _scanner.EffectiveThresholdDb
                : _trackThreshold.Value;

        private void PresetChanged(object? sender, EventArgs e)
        {
            if (_loadingScanUi) return;
            int i = _lstPresets.PresetIndex;
            if (i <= 0)
            {
                ReadScanSettingsFromUi();
                return;
            }
            var p = ScanPresets[i];
            _loadingScanUi = true;
            _numStart.Value = (decimal)p.Start;
            _numStop.Value = (decimal)p.Stop;
            _numStep.Value = (decimal)p.Step;
            if (i == CbPresetIndex || IsLawEnforcementPreset(i))
            {
                _chkAutoMode.Checked = true;
                if (i == CbPresetIndex) rdoDemodAm.Checked = true;
                else rdoDemodNarrowFm.Checked = true;
            }
            else if (i == 8 || i == 10) // FRS/GMRS or LE UHF
            {
                _chkAutoMode.Checked = true;
                rdoDemodNarrowFm.Checked = true;
            }
            _loadingScanUi = false;
            ReadScanSettingsFromUi();
            if (_scanRangeError == null && _scanSettings.AutoSelectMode)
                SelectModeForBand(p.Start);
        }

        private IReadOnlyList<ScanRange>? SelectedScanRanges() => _lstPresets.CheckedPresetIndices.Count <= 1
            ? null
            : _lstPresets.CheckedPresetIndices.Select(i =>
            {
                var p = ScanPresets[i];
                return new ScanRange(p.Name, p.Start, p.Stop, p.Step, i == CbPresetIndex);
            }).ToArray();

        private void ToggleScan(bool useRobot)
        {
            CancelReceiverRecovery();
            if (_scanner != null && _scanner.State != ScanState.Idle)
            {
                if (_robotScanActive == useRobot) StopScan();
                return;
            }

            string? error = TryStartScan(useRobot);
            if (error != null)
                MessageBox.Show(this, error, "Scanner", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// <summary>Starts a scan from idle. Returns why it could not start, or null.</summary>
        private string? TryStartScan(bool useRobot)
        {
            if (useRobot && _robot == null)
                return "The scan robot is unavailable. You can still start a normal scan.";

            if (_pipeline == null || !btnStop.Enabled)
                return "Open the device and press Start (receiving) before scanning.";

            ReadScanSettingsFromUi();
            _scanner ??= CreateScanner();
            _scanOriginalMHz = numFrequency.Value;
            _scanner.SetKnownFrequency((double)_scanOriginalMHz * 1_000_000);
            _robotScanActive = useRobot;
            if (useRobot) _robot!.AttachScanner(_scanner);

            // Wideband hops need the full tuner bandwidth before the initial retune and flush.
            _sdr?.SetTunerBandwidth(0);
            if (!_scanner.Start(out string error, SelectedScanRanges()))
            {
                _sdr?.SetTunerBandwidth((uint)numTunerBandwidth.Value * 1000);
                if (useRobot) _robot!.DetachScanner(_scanner);
                _robotScanActive = false;
                UpdateScanUi();
                return error;
            }

            if (_scanSettings.AutoSelectMode) SelectModeForBand(_scanner.CurrentRange!.StartMHz);
            _noiseFloorDb = float.NaN;
            ApplyLinkedSquelch();
            _scanTimer.Start();
            KeepSystemAwake(true);
            RefreshScanMute();
            UpdateScanUi();
            return null;
        }

        private SignalScanner CreateScanner()
        {
            var sc = new SignalScanner(_scanSettings, hz => RetuneRadio(hz, flush: false), () => _pipeline,
                () => (int)(numSampleRate.Value * 1_000_000m));
            sc.SignalLocked += OnScanLocked;
            sc.Updated += OnScanUpdated;
            sc.QuietChannelMeasured += OnQuietChannelMeasured;
            sc.RangeChanged += range =>
            {
                InvalidateSquelchCalibration();
                if (_scanSettings.AutoSelectMode) SelectModeForRange(range.StartMHz, range);
            };
            sc.StreamProblem += OnStreamProblem;
            return sc;
        }

        private void OnStreamProblem(string message, bool fatal)
        {
            _robot?.Logger.LogWarn("Receiver", message);
            if (fatal)
            {
                bool robotScan = _robotScanActive;
                StopScan();
                BeginReceiverRecovery(robotScan);
                return;
            }
            lblStatus.Text = message;
            lblStatus.ForeColor = Color.Orange;
        }

        private void StopScan()
        {
            CancelReceiverRecovery();
            if (_scanner == null || _scanner.State == ScanState.Idle)
                return;

            bool wasLocked = _scanner.State == ScanState.Locked;
            _scanner.Stop();
            if (_robotScanActive) _robot?.DetachScanner(_scanner);
            _robotScanActive = false;
            _scanTimer.Stop();
            KeepSystemAwake(false);
            _scanRangeError = null;
            RefreshScanMute();
            _sdr?.SetTunerBandwidth((uint)numTunerBandwidth.Value * 1000);

            if (!wasLocked)
            {
                numFrequency.Value = _scanOriginalMHz;
                RetuneRadio((uint)Math.Round(_scanOriginalMHz * 1_000_000m));
            }
            UpdateScanUi();
        }

        private void OnScanLocked(double hz, double db)
        {
            decimal mhz = Math.Round((decimal)hz / 1_000_000m, 6);
            if (_scanSettings.AutoSelectMode)
                SelectModeForBand((double)mhz);

            _updatingScanFrequency = true;
            try { numFrequency.Value = Math.Clamp(mhz, numFrequency.Minimum, numFrequency.Maximum); }
            finally { _updatingScanFrequency = false; }
            RefreshScanMute();

            string channel = (_scanner?.CurrentRange?.UseCbChannels ?? _scanSettings.UseCbChannels) && CbChannels.TryGetChannel(hz, out var cb) ? cb.Label : "";
            lblStatus.Text = $"Scanner locked: {(channel.Length > 0 ? $"CB {channel} " : "")}{mhz:0.0000} MHz (+{db:F0} dB)";
            lblStatus.ForeColor = Color.Green;

            if (_scanSettings.LogDetections)
            {
                var entry = new ScanDetectionLogEntry(AppTime.Now, (double)mhz, db, GetDemodulationMode().ToString(), channel);
                try
                {
                    _scanLog ??= new ScanDetectionLog(Path.Combine(LayoutDirectory, "scan-logs"));
                    _scanLog.Append(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lblStatus.Text = $"Detection log could not be saved: {ex.Message}";
                    lblStatus.ForeColor = Color.Red;
                }
                var item = new ListViewItem(new[] { entry.Time.ToString("HH:mm:ss"), entry.MHz.ToString("0.0000"), $"+{entry.Db:F0}", entry.Mode, entry.Channel });
                _lstLog.Items.Insert(0, item);
                while (_lstLog.Items.Count > ScanDetectionLog.MaxRecentEntries)
                    _lstLog.Items.RemoveAt(_lstLog.Items.Count - 1);
                UpdateCardStates();
            }
        }

        private ScanState _lastScanUiState = ScanState.Idle;
        private bool _lastScanUiStartupSettling;
        private long _lastScanUiTick;

        private void OnScanUpdated()
        {
            if (_scanner == null) return;
            RefreshScanMute();
            // Repaint the readouts at most ~12 times a second; state changes always go through immediately.
            var state = _scanner.State;
            long now = Environment.TickCount64;
            bool settling = _scanner.IsStartupSettling;
            if (state == _lastScanUiState && settling == _lastScanUiStartupSettling && now - _lastScanUiTick < 80) return;
            _lastScanUiState = state;
            _lastScanUiStartupSettling = settling;
            _lastScanUiTick = now;
            UpdateScanUi();
            if (_chkAutoThreshold.Checked) RefreshThresholdLabel();
        }

        private void RefreshScanMute()
        {
            bool muted = _scanner != null && _scanner.State == ScanState.Scanning;
            if (muted == _scanMuted) return;
            _scanMuted = muted;
            UpdateDemodulatorSettings();
        }

        private void UpdateScanUi()
        {
            var sc = _scanner;
            var state = sc?.State ?? ScanState.Idle;
            bool running = state != ScanState.Idle;

            UpdateWorkspaceStatus();
            ApplyLinkedSquelch();
            _btnScanToggle.Text = running && !_robotScanActive ? "Stop normal scan" : "Start normal scan";
            _btnRobotScan.Text = running && _robotScanActive ? "Stop robot scan" : "Start robot scan";
            _btnScanToggle.Enabled = !running || !_robotScanActive;
            _btnRobotScan.Enabled = _robot != null && (!running || _robotScanActive);
            _btnResume.Enabled = state == ScanState.Locked;
            _btnLockout.Enabled = true;
            foreach (Control c in new Control[] { _numStart, _numStop, _numStep, _cmbMethod, _lstPresets })
                c.Enabled = true;
            UpdateCardStates();

            // Visual indicator: red border when locked
            bool isLocked = state == ScanState.Locked;
            _cardScanManager.CustomBorderColor = isLocked ? Color.Red : null;
            _cardDetect.CustomBorderColor = isLocked ? Color.Red : null;
            _cardBehave.CustomBorderColor = isLocked ? Color.Red : null;

            if (sc == null || !running)
            {
                _lblScanStatus.Text = "Idle - choose normal or robot scan";
                _lblScanStatus.ForeColor = Color.FromArgb(150, 156, 170);
                if (sc != null) _scanGraph.SetData(sc.Strength, sc.ChannelHz, -1, false,
                    _scanSettings.UseCbChannels || _scanSettings.PresetNames?.Contains(ScanPresets[CbPresetIndex].Name) == true);
                return;
            }

            int marker = state == ScanState.Locked ? sc.LockedChannelIndex : -1;

            _scanGraph.SetData(sc.Strength, sc.ChannelHz, marker, true,
                _scanSettings.UseCbChannels || _scanSettings.PresetNames?.Contains(ScanPresets[CbPresetIndex].Name) == true);
            _lblScanStatus.Text = sc.IsStartupSettling
                ? "Settling radio before scanning..."
                : sc.IsBandSettling ? "Settling radio for next band..."
                : state == ScanState.Locked
                ? $"LOCKED {(sc.CurrentRange?.UseCbChannels == true && CbChannels.TryGetChannel(sc.LockedHz, out var cb) ? $"CB {cb.Label} " : "")}{sc.LockedHz / 1e6:0.0000} MHz  signal +{sc.LockedStrengthDb:F1} dB  (floor {sc.NoiseFloorDb:F1} dBFS)"
                : $"Scanning {sc.CurrentHz / 1e6:F3} MHz   floor {sc.NoiseFloorDb:F1} dBFS   sweeps: {sc.SweepCount}";
            if (_scanRangeError != null) _lblScanStatus.Text += $"  |  {_scanRangeError}";
            _lblScanStatus.ForeColor = _scanRangeError != null ? Color.Orange
                : state == ScanState.Locked ? Color.FromArgb(90, 220, 130) : Color.FromArgb(90, 190, 255);
        }

        /// <summary>Lights up cards whose controls are usable right now and dims the rest.</summary>
        private void UpdateCardStates()
        {
            if (_cardScanManager == null) return;
            bool open = btnClose.Enabled;
            bool receiving = btnStop.Enabled;
            var state = _scanner?.State ?? ScanState.Idle;
            bool running = state != ScanState.Idle;
            bool spectrumOn = open && chkSpectrumEnabled.Checked;
            var amber = Color.FromArgb(196, 130, 20);
            var blue = Color.FromArgb(0, 120, 190);
            var green = CardGroupBox.ActiveBadgeColor;

            static void Set(CardGroupBox c, bool active, string? badge = null, Color? badgeColor = null)
            {
                c.Active = active;
                c.BadgeText = badge;
                c.BadgeColor = badgeColor;
            }

            Set(groupBox1, true, _deviceOpening ? "OPENING DEVICE" : receiving ? "RECEIVING" : open ? "DEVICE READY" : "NO DEVICE OPEN", receiving ? green : open ? blue : amber);
            Set(groupBox6, spectrumOn, spectrumOn ? null : open ? "OFF" : "OPEN DEVICE");

            bool usable = receiving || running;
            string wait = "START RECEIVING";
            Set(_cardDetect, usable, usable ? (_chkAutoThreshold.Checked ? "AUTO" : "MANUAL") : wait, usable ? blue : null);
            Set(_cardBehave, usable, usable ? null : wait);
            Set(_cardScanManager, usable,
                state == ScanState.Locked ? "LOCKED ON SIGNAL" : running ? "SCANNING" : usable ? "IDLE" : wait,
                state == ScanState.Locked ? green : running ? blue : usable ? CardGroupBox.InactiveBadgeColor : null);
            Set(_cardGraph, running, running ? "LIVE" : "NOT SCANNING");
            bool hasLog = _scanLog != null && _scanLog.Count > 0;
            Set(_cardLog, running || hasLog, hasLog
                ? $"{_scanLog!.Count} SAVED / {_lstLog.Items.Count} SHOWN"
                : running ? "LISTENING" : "EMPTY");
            bool hasLock = _lstLockouts.Items.Count > 0;
            Set(_cardLock, usable || hasLock, hasLock ? $"{_lstLockouts.Items.Count} SKIPPED" : null);

            _cardScanManager.Enabled = true;
            if (!_layoutReady) return;
            var deviceCards = new[] { _cardScanManager, _cardDetect, _cardBehave };
            foreach (var c in deviceCards)
                if (c != null)
                    foreach (Control child in c.Controls)
                        child.Enabled = c.Active;
        }

        private void LockOutCurrent()
        {
            double mhz = _scanner is { State: ScanState.Locked } ? _scanner.LockedHz / 1e6 : (double)numFrequency.Value;
            mhz = Math.Round(mhz, 6);
            if (!_scanSettings.LockoutsMHz.Contains(mhz))
                _scanSettings.LockoutsMHz.Add(mhz);
            RefreshLockoutList();
            if (_scanner is { State: ScanState.Locked })
                _scanner.Resume();
        }

        private void RemoveSelectedLockout()
        {
            int i = _lstLockouts.SelectedIndex;
            if (i < 0 || i >= _scanSettings.LockoutsMHz.Count) return;
            _scanSettings.LockoutsMHz.RemoveAt(i);
            RefreshLockoutList();
        }

        private void RefreshLockoutList()
        {
            _lstLockouts.Items.Clear();
            foreach (double mhz in _scanSettings.LockoutsMHz)
                _lstLockouts.Items.Add($"{mhz:0.0000} MHz");
            UpdateLockoutTabTitle();
            UpdateCardStates();
        }

        private void SaveScanLog()
        {
            if (_scanLog == null || _scanLog.Count == 0)
            {
                MessageBox.Show("The detection log is empty.", "Scanner", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using var dlg = new SaveFileDialog { Filter = "CSV (*.csv)|*.csv", FileName = $"scan-log-{DateTime.Now:yyyyMMdd-HHmmss}.csv" };
            if (dlg.ShowDialog() != DialogResult.OK) return;
            try
            {
                _scanLog.ExportTo(dlg.FileName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, $"Could not export the detection log: {ex.Message}", "Scanner",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void SelectModeForBand(double mhz) =>
            SelectModeForRange(mhz, _scanner is { State: not ScanState.Idle } ? _scanner.CurrentRange : null);

        private void SelectModeForRange(double mhz, ScanRange? range)
        {
            string? presetName = range?.PresetName ?? _scanSettings.PresetName;
            double start = range?.StartMHz ?? _scanSettings.StartMHz;
            double stop = range?.StopMHz ?? _scanSettings.StopMHz;
            double step = range?.StepKHz ?? _scanSettings.StepKHz;
            var preset = ScanPresets.FirstOrDefault(p => p.Name == presetName
                && p.Start == start && p.Stop == stop && p.Step == step);
            DemodulationMode? mode = (range?.UseCbChannels ?? _scanSettings.UseCbChannels) && CbChannels.TryGetChannel(mhz * 1e6, out var cb)
                ? cb.Mode : preset.Mode ?? mhz switch
            {
                >= 87.5 and <= 108 => DemodulationMode.WideFm,
                > 108 and <= 137 => DemodulationMode.Am,
                >= 25 and <= 30 => DemodulationMode.Am,
                >= 137 and <= 174 => DemodulationMode.NarrowFm,
                >= 462 and <= 468 => DemodulationMode.NarrowFm,
                >= 430 and <= 470 => DemodulationMode.NarrowFm,
                _ => null
            };
            RadioButton? target = mode switch
            {
                DemodulationMode.WideFm => rdoDemodWideFm,
                DemodulationMode.NarrowFm => rdoDemodNarrowFm,
                DemodulationMode.Am => rdoDemodAm,
                DemodulationMode.Usb => rdoDemodUsb,
                DemodulationMode.Lsb => rdoDemodLsb,
                _ => null
            };
            if (target != null) target.Checked = true;
        }

        private static bool IsLawEnforcementPreset(int index) =>
            index == LawEnforcementVhfPresetIndex || index == LawEnforcementUhfPresetIndex;
    }
}
