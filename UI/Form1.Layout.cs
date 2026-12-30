using System.Text.Json;

namespace RandySDR
{
    public enum OperatingMode { Scan, Manual }

    public partial class Form1
    {
        private Panel _workspaceScroll = null!;
        private SplitContainer _workspace = null!;
        private Panel _scanRegion = null!, _manualRegion = null!;
        private Panel _radioViewport = null!;
        private TabPage _scanRadioPage = null!;
        private TabPage? _lockoutsPage;
        private TabControl _scanControls = null!;
        private TableLayoutPanel _scanGrid = null!;
        private TableLayoutPanel _manualGrid = null!;
        private TabControl _scanResults = null!;
        private CheckBox _showScanResults = null!;
        private int _scanResultsHeight;
        private RadioButton _scanModeButton = null!, _manualModeButton = null!;
        private FrequencyTapeControl _frequencyTape = null!;
        private CheckBox _autoStep = null!, _centerOnClick = null!;
        private Label _workspaceStatusLabel = null!;
        private OperatingMode _operatingMode = OperatingMode.Scan;
        private DashboardLayout _presetLayout = new();
        private bool _changingMode;
        private bool _layoutReady;
        private readonly string? _layoutDirectory;
        private string LayoutDirectory => _layoutDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RandySDR");

        private void BuildMainLayout()
        {
            SuspendLayout();
            foreach (var card in new[] { groupBox1, groupBox2, groupBox3, groupBox4, groupBoxAudio, groupBox6 })
                Controls.Remove(card);

            var toolbar = CreateWorkspaceToolbar();
            _workspaceScroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(6) };
            _workspace = new SplitContainer
            {
                Name = "presetSplitter", Orientation = Orientation.Horizontal,
                Size = new Size(1100, 700), SplitterWidth = 6, SplitterDistance = 280,
                Panel1MinSize = 200, Panel2MinSize = 300
            };
            _workspaceScroll.Controls.Add(_workspace);
            _workspaceScroll.ClientSizeChanged += (_, _) => SizeWorkspace();
            _workspace.SplitterMoved += (_, _) =>
            {
                if (!_layoutReady || _changingMode) return;
                int spectrumHeight = _operatingMode == OperatingMode.Scan
                    ? _workspace.Height - _workspace.SplitterWidth - _workspace.SplitterDistance
                    : _workspace.SplitterDistance;
                SetModeDistance(spectrumHeight * 96 / DeviceDpi);
                _changingMode = true;
                try { ApplyModeDistance(); }
                finally { _changingMode = false; }
                SavePresetLayout();
            };
            chkSpectrumEnabled.CheckedChanged += (_, _) => UpdateSpectrumTrack();
            BuildRadioCards();
            lblStatus.Dock = DockStyle.Bottom;
            lblStatus.AutoSize = false;
            lblStatus.Height = Math.Max(lblStatus.Height, Font.Height + 12);
            Controls.Add(_workspaceScroll);
            Controls.Add(toolbar);
            Controls.Add(lblStatus);
            Controls.SetChildIndex(_workspaceScroll, 0);
            Controls.SetChildIndex(toolbar, 1);
            Controls.SetChildIndex(lblStatus, 2);
            ResumeLayout(true);
        }

        private FlowLayoutPanel CreateWorkspaceToolbar()
        {
            var toolbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(6)
            };
            var modes = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            _scanModeButton = new RadioButton
            {
                Name = "modeScan", Text = "Scan", Appearance = Appearance.Button,
                AutoSize = true, Checked = true, AccessibleName = "Scan mode"
            };
            _manualModeButton = new RadioButton
            {
                Name = "modeManual", Text = "Manual", Appearance = Appearance.Button,
                AutoSize = true, AccessibleName = "Manual mode"
            };
            _scanModeButton.CheckedChanged += (_, _) => { if (_scanModeButton.Checked) SwitchMode(OperatingMode.Scan); };
            _manualModeButton.CheckedChanged += (_, _) => { if (_manualModeButton.Checked) SwitchMode(OperatingMode.Manual); };
            modes.Controls.AddRange(new Control[] { _scanModeButton, _manualModeButton });
            var reset = new Button { Name = "resetLayout", Text = "Reset Layout", AutoSize = true };
            reset.Click += (_, _) => ResetModeLayout();
            var settings = new Button { Text = "Settings...", AutoSize = true };
            settings.Click += (_, _) => OpenRobotSettings();
            _autoStep = new CheckBox { Name = "autoStep", Text = "Auto-Step", AutoSize = true, Checked = true };
            _centerOnClick = new CheckBox { Name = "centerOnClick", Text = "Center on click", AutoSize = true };
            _centerOnClick.CheckedChanged += (_, _) => picSpectrum.CenterOnClick = _centerOnClick.Checked;
            _showScanResults = new CheckBox { Name = "showScanResults", Text = "Hits / Activity", AutoSize = true, Checked = true };
            _showScanResults.CheckedChanged += (_, _) =>
            {
                if (!_layoutReady) return;
                if (!_showScanResults.Checked) RememberScanResultsHeight();
                UpdateScanResultsTrack();
            };
            _workspaceStatusLabel = new Label
            {
                Name = "lblWorkspaceStatus", AccessibleName = "Application status",
                Text = "Device closed", AutoSize = true, Anchor = AnchorStyles.Left,
                ForeColor = Color.FromArgb(150, 220, 255), Margin = new Padding(12, 0, 3, 0)
            };
            toolbar.Controls.AddRange(new Control[] { modes, reset, settings, chkSpectrumEnabled, _showScanResults, _autoStep, _centerOnClick, _workspaceStatusLabel });
            return toolbar;
        }

        private void BuildRadioCards()
        {
            cmbDevices.Width = 230;
            var device = CompactRow(cmbDevices);
            groupBox1.Controls.Clear();
            groupBox1.Text = "Radio";
            groupBox1.Padding = new Padding(10, 4, 10, 6);
            foreach (var button in new[] { btnOpen, btnClose, btnStart, btnStop })
            {
                button.AutoSize = true;
                button.AutoSizeMode = AutoSizeMode.GrowAndShrink;
                device.Controls.Add(button);
            }
            groupBox2.Controls.Remove(label1);
            numFrequency.Margin = Padding.Empty;
            numFrequency.Width = Math.Max(numFrequency.MinimumSize.Width,
                numFrequency.Controls.Cast<Control>().Max(control => control.Right) + 4);
            numFrequency.Height = Math.Max(numFrequency.MinimumSize.Height,
                numFrequency.Controls.Cast<Control>().Max(control => control.Bottom) + 4);
            numFrequency.BackColor = groupBox1.BackColor;
            groupBox1.BackColorChanged += (_, _) => numFrequency.BackColor = groupBox1.BackColor;

            foreach (var track in new[] { trackTunerGain, trackRxBandwidth })
            {
                track.MinimumSize = new Size(140, 32);
                track.AutoSize = false;
                track.Size = new Size(140, 32);
                track.Dock = DockStyle.None;
            }
            var gain = VerticalRows(CompactRow(chkTunerAGC, trackTunerGain, lblTunerGain),
                CompactRow(chkRtlAGC, chkOffsetTuning, lblClip),
                CompactRow(lblRxBandwidth, trackRxBandwidth),
                CompactRow(rdoQuadrature, rdoDirectSamplingI, rdoDirectSamplingQ));
            var demodulation = VerticalRows(CompactRow(rdoDemodAm, rdoDemodWideFm, rdoDemodNarrowFm,
                rdoDemodUsb, rdoDemodLsb, rdoDemodRaw, rdoDemodCw), CompactRow(chkDeEmphasis, lblFreqOffset));

            BuildAudioPanel();
            BuildSpectrumCard();
            var advanced = VerticalRows(FieldRow((label2, numSampleRate), (labelBandwidth, numTunerBandwidth)),
                CompactRow(label3, numPpm, btnPpm0, btnPpmMinus50, btnPpmPlus50, btnPpmHelp),
                CompactRow(btnDiagnostics, btnScan, chkSwapIQ, chkInvertDemod));
            var sections = new RadioSectionsLayout
            {
                AutoSize = true, ColumnCount = 2, RowCount = 4,
                Dock = DockStyle.Top, Margin = Padding.Empty, Padding = Padding.Empty, BackColor = groupBox1.BackColor
            };
            sections.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            sections.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            for (int i = 0; i < sections.RowCount; i++) sections.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
            AddRadioSection(sections, "Device & Control", device, 0, 0, 2);
            AddRadioSection(sections, "Audio & Signal", groupBoxAudio.Controls[0], 0, 1, 2);
            AddRadioSection(sections, "Demodulation Mode", demodulation, 0, 2, 2);
            AddRadioSection(sections, "Gain & Input", gain, 0, 3);
            AddRadioSection(sections, "Advanced Tuning", advanced, 1, 3);
            groupBox1.Controls.Add(sections);
            AddWorkspaceCard(groupBox1, "radio", 600);
            AddWorkspaceCard(groupBox6, "spectrum", 350);
        }

        private static void AddRadioSection(TableLayoutPanel layout, string title, Control content, int column, int row, int columnSpan = 1)
        {
            var section = new TableLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 2,
                Dock = DockStyle.Fill, Margin = new Padding(3), Padding = new Padding(6, 4, 6, 3),
                BackColor = CardGroupBox.CardColor
            };
            section.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            section.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            section.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            section.Controls.Add(new Label
            {
                Text = title, AutoSize = true, ForeColor = CardGroupBox.AccentColor,
                Font = new Font("Segoe UI Semibold", 9f), Margin = new Padding(0, 0, 0, 2),
                BackColor = section.BackColor, UseMnemonic = false
            }, 0, 0);
            content.Dock = DockStyle.None;
            content.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            content.Margin = Padding.Empty;
            section.Controls.Add(content, 0, 1);
            layout.Controls.Add(section, column, row);
            if (columnSpan > 1) layout.SetColumnSpan(section, columnSpan);
        }

        private static FlowLayoutPanel VerticalRows(params Control[] rows)
        {
            var column = new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty
            };
            foreach (var row in rows)
            {
                row.Dock = DockStyle.None;
                row.Anchor = AnchorStyles.Left;
                column.Controls.Add(row);
            }
            return column;
        }

        private void BuildSpectrumCard()
        {
            var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3 };
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var options = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true };
            options.Controls.Add(chkSpecAuto);
            foreach (var slider in new[] { trackSpecZoom, trackSpecRange, trackSpecRef })
            {
                slider.AutoSize = false;
                slider.Size = new Size(140, 32);
            }
            var sliders = FieldRow((lblSpecZoom, trackSpecZoom), (lblSpecRange, trackSpecRange), (lblSpecRef, trackSpecRef));
            groupBox6.Controls.Clear();
            groupBox6.Padding = new Padding(10, 4, 10, 8);
            picSpectrum.Dock = DockStyle.Fill;
            content.Controls.Add(options, 0, 0);
            content.Controls.Add(sliders, 0, 1);
            content.Controls.Add(picSpectrum, 0, 2);
            groupBox6.Controls.Add(content);
        }

        private static void AddWorkspaceCard(CardGroupBox card, string id, int height)
        {
            card.Name = id;
            card.CollapseEnabled = false;
            card.Dock = DockStyle.None;
            card.Location = Point.Empty;
            card.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            card.AutoSize = false;
            card.Margin = Padding.Empty;
            card.Height = height;
        }

        private void InitializePresetLayouts()
        {
            var store = new DashboardLayoutStore(LayoutDirectory);
            if (store.Exists)
            {
                try { _presetLayout = store.Load(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    MessageBox.Show(this, $"Could not load layout: {ex.Message}", "Layout",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            ApplyRobotColumnVisibility();

            groupBox6.Dock = DockStyle.Fill;
            _workspace.Panel1.Controls.Add(groupBox6);
            _scanControls = new TabControl { Dock = DockStyle.Fill, Name = "scanControls" };
            _scanRadioPage = new TabPage("Radio") { BackColor = CardGroupBox.CardColor };
            _scanControls.TabPages.Add(_scanRadioPage);
            AddScanSetupTab();
            AddLockoutsTab();
            _scanResults = new TabControl { Dock = DockStyle.Fill, Name = "scanResults" };
            AddCardTab(_scanResults, "Hits / Log", _cardLog, 600, 160);
            AddCardTab(_scanResults, "Activity", _cardGraph, 600, 220);
            _scanGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
            _scanGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
            _scanGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
            _scanGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 62));
            _scanGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 38));
            _scanGrid.ClientSizeChanged += (_, _) =>
            {
                // The controls column stops growing on wide screens so the clip list gets the extra room.
                var controls = _scanGrid.ColumnStyles[0];
                float width = Math.Min(_scanGrid.ClientSize.Width * 0.42f, 740f * DeviceDpi / 96);
                if (width <= 0) return;
                _scanGrid.SuspendLayout();
                controls.Width = width;
                controls.SizeType = SizeType.Absolute;
                _scanGrid.ColumnStyles[1].Width = 100;
                _scanGrid.ResumeLayout(true);
                var row = _scanGrid.RowStyles[1];
                if (row.SizeType != SizeType.Absolute || row.Height == 0) return;
                int maximum = Math.Max(1, _scanGrid.ClientSize.Height - 200 * DeviceDpi / 96);
                if (row.Height > maximum) row.Height = maximum;
            };
            _scanGrid.Controls.Add(_scanControls, 0, 0);
            _scanGrid.SetRowSpan(_scanControls, 2);
            _scanGrid.Controls.Add(ScrollableCard(_cardRobot, 600, 480), 1, 0);
            _scanGrid.Controls.Add(_scanResults, 1, 1);
            _scanRegion = new Panel { Dock = DockStyle.Fill, Name = "scanRegion" };
            _scanRegion.Controls.Add(_scanGrid);

            _manualGrid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
            _manualGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _manualGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _manualGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            _frequencyTape = new FrequencyTapeControl(numFrequency)
            {
                Dock = DockStyle.Top,
                MinimumHz = (long)(numFrequency.Minimum * 1_000_000),
                MaximumHz = (long)Math.Min(uint.MaxValue, numFrequency.Maximum * 1_000_000),
                FrequencyHz = (long)(numFrequency.Value * 1_000_000),
                Enabled = numFrequency.Enabled
            };
            _frequencyTape.ValueChanged += (_, _) => TuneManualFrequency(_frequencyTape.FrequencyHz);
            picSpectrum.SetTunedFrequency(_frequencyTape.FrequencyHz);
            picSpectrum.FrequencyTuneRequested += SpectrumFrequencyTuneRequested;
            var tapeScroll = new Panel
            {
                Dock = DockStyle.Fill, AutoScroll = true,
                MinimumSize = new Size(0, _frequencyTape.GetPreferredSize(Size.Empty).Height
                    + SystemInformation.HorizontalScrollBarHeight)
            };
            tapeScroll.Controls.Add(_frequencyTape);
            _manualGrid.Controls.Add(tapeScroll, 0, 0);
            _radioViewport = ScrollableCard(groupBox1, 1000, 600);
            _manualRegion = new Panel { Dock = DockStyle.Fill, Name = "manualRegion" };
            _manualRegion.Controls.Add(_manualGrid);
            _workspace.Panel2.Controls.Add(_manualRegion);
            _workspace.Panel2.Controls.Add(_scanRegion);
            SizeWorkspace();
            _layoutReady = true;
            SwitchMode(OperatingMode.Scan);
        }

        private static void AddCardTab(TabControl tabs, string title, CardGroupBox card, int width, int height)
        {
            var page = new TabPage(title) { BackColor = CardGroupBox.CardColor };
            page.Controls.Add(ScrollableCard(card, width, height));
            tabs.TabPages.Add(page);
        }

        /// <summary>Scan manager beside detection and behaviour when there is room, stacked otherwise.</summary>
        private void AddScanSetupTab()
        {
            var page = new TabPage("Scan") { BackColor = CardGroupBox.CardColor };
            var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            viewport.Controls.AddRange(new Control[] { _cardScanManager, _cardDetect, _cardBehave });
            static int ContentHeight(CardGroupBox card, int width) =>
                card.Controls[0].GetPreferredSize(new Size(width - card.Padding.Horizontal, 0)).Height
                    + card.HeaderHeight + card.Padding.Vertical;
            void Arrange()
            {
                int width = Math.Max(360 * DeviceDpi / 96, viewport.ClientSize.Width - SystemInformation.VerticalScrollBarWidth);
                var origin = viewport.AutoScrollPosition;
                if (width >= 620 * DeviceDpi / 96)
                {
                    int gap = 4 * DeviceDpi / 96;
                    int left = (width - gap) / 2, right = width - gap - left;
                    int detect = ContentHeight(_cardDetect, right);
                    int total = Math.Max(ContentHeight(_cardScanManager, left), detect + gap + ContentHeight(_cardBehave, right));
                    _cardScanManager.SetBounds(origin.X, origin.Y, left, total);
                    _cardDetect.SetBounds(origin.X + left + gap, origin.Y, right, detect);
                    _cardBehave.SetBounds(origin.X + left + gap, origin.Y + detect + gap, right, total - detect - gap);
                }
                else
                {
                    int top = origin.Y;
                    foreach (var card in new[] { _cardScanManager, _cardDetect, _cardBehave })
                    {
                        card.SetBounds(origin.X, top, width, ContentHeight(card, width));
                        top = card.Bottom;
                    }
                }
            }
            viewport.ClientSizeChanged += (_, _) => Arrange();
            viewport.VisibleChanged += (_, _) => Arrange();
            _lblThreshold.SizeChanged += (_, _) => Arrange();
            _lblSquelchLinkStatus.SizeChanged += (_, _) => Arrange();
            Arrange();
            page.Controls.Add(viewport);
            _scanControls.TabPages.Add(page);
        }

        /// <summary>Manual and robot lockouts share one tab in equal halves.</summary>
        private void AddLockoutsTab()
        {
            _lockoutsPage = new TabPage("Lockouts") { BackColor = CardGroupBox.CardColor };
            var halves = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, AutoScroll = true };
            halves.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            halves.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            halves.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            foreach (var card in new[] { _cardLock, _cardRobotLock })
            {
                card.Dock = DockStyle.Fill;
                card.MinimumSize = new Size(0, 220 * DeviceDpi / 96);
                halves.Controls.Add(card);
            }
            // Percent rows would otherwise shrink below the card minimum and overlap.
            halves.AutoScrollMinSize = new Size(0, 2 * (_cardLock.MinimumSize.Height + _cardLock.Margin.Vertical));
            _lockoutsPage.Controls.Add(halves);
            _scanControls.TabPages.Add(_lockoutsPage);
            UpdateLockoutTabTitle();
        }

        private void UpdateLockoutTabTitle()
        {
            if (_lockoutsPage == null) return;
            int count = _lstLockouts.Items.Count + _robotLockoutCount;
            _lockoutsPage.Text = count > 0 ? $"Lockouts ({count})" : "Lockouts";
        }

        private static Panel ScrollableCard(CardGroupBox card, int minimumWidth, int minimumHeight)
        {
            var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            card.Location = Point.Empty;
            viewport.Controls.Add(card);
            void ResizeCard()
            {
                int width = Math.Max(minimumWidth, viewport.ClientSize.Width - SystemInformation.VerticalScrollBarWidth);
                int height = minimumHeight;
                if (card.Controls.Count == 1 && card.Controls[0].AutoSize)
                    height = Math.Max(height, card.Controls[0].GetPreferredSize(new Size(width - card.Padding.Horizontal, 0)).Height
                        + card.HeaderHeight + card.Padding.Vertical);
                card.Size = new Size(width, Math.Max(height, viewport.ClientSize.Height - SystemInformation.HorizontalScrollBarHeight));
                viewport.PerformLayout();
            }
            viewport.ClientSizeChanged += (_, _) => ResizeCard();
            // A transient wider layout can leave a stale scroll range behind until the panel is shown.
            viewport.VisibleChanged += (_, _) => ResizeCard();
            ResizeCard();
            return viewport;
        }

        private void SwitchMode(OperatingMode mode)
        {
            if (!_layoutReady || _changingMode) return;
            if (mode == OperatingMode.Manual && _operatingMode != OperatingMode.Manual)
            {
                StopScan();
                _robotTimer.Stop();
            }
            _changingMode = true;
            try
            {
                _workspace.Panel2Collapsed = false;
                _operatingMode = mode;
                _scanModeButton.Checked = mode == OperatingMode.Scan;
                _manualModeButton.Checked = mode == OperatingMode.Manual;
                _workspace.Panel1MinSize = 200;
                _workspace.Panel2MinSize = 200;
                if (mode == OperatingMode.Scan)
                {
                    _scanRadioPage.Controls.Add(_radioViewport);
                    _scanControls.SelectedTab = _scanRadioPage;
                    _workspace.Panel1.Controls.Add(_scanRegion);
                    _workspace.Panel2.Controls.Add(groupBox6);
                    _workspace.Panel1MinSize = 300;
                }
                else
                {
                    _manualGrid.Controls.Add(_radioViewport, 0, 1);
                    _workspace.Panel1.Controls.Add(groupBox6);
                    _workspace.Panel2.Controls.Add(_manualRegion);
                    _workspace.Panel2MinSize = 300;
                }
                _scanRegion.Visible = mode == OperatingMode.Scan;
                _manualRegion.Visible = mode == OperatingMode.Manual;
                _autoStep.Visible = _centerOnClick.Visible = mode == OperatingMode.Manual;
                _showScanResults.Visible = mode == OperatingMode.Scan;
                if (mode == OperatingMode.Scan) _robotTimer.Start();
                UpdateSpectrumTrack();
            }
            finally { _changingMode = false; }
        }

        private void SizeWorkspace()
        {
            if (_workspace == null) return;
            _changingMode = true;
            try
            {
                _workspace.Size = new Size(Math.Max(1100, _workspaceScroll.ClientSize.Width - 12),
                    Math.Max(700 * DeviceDpi / 96, _workspaceScroll.ClientSize.Height - 12));
                if (_layoutReady) ApplyModeDistance();
            }
            finally { _changingMode = false; }
        }

        private void ApplyModeDistance()
        {
            if (_workspace.Panel2Collapsed) return;
            int saved = _operatingMode == OperatingMode.Scan ? _presetLayout.ScanSplitterDistance : _presetLayout.ManualSplitterDistance;
            int desired = (saved > 0 ? DashboardLayoutStore.ClampDistance(saved) : DashboardLayoutStore.DefaultDistance)
                * DeviceDpi / 96;
            int spectrumMinimum = _operatingMode == OperatingMode.Scan ? _workspace.Panel2MinSize : _workspace.Panel1MinSize;
            int otherMinimum = _operatingMode == OperatingMode.Scan ? _workspace.Panel1MinSize : _workspace.Panel2MinSize;
            int spectrumHeight = PanelLayoutEngine.ClampSplitterDistance(desired, _workspace.ClientSize.Height,
                _workspace.SplitterWidth, Math.Max(spectrumMinimum, DashboardLayoutStore.MinimumDistance * DeviceDpi / 96),
                otherMinimum);
            _workspace.SplitterDistance = _operatingMode == OperatingMode.Scan
                ? _workspace.Height - _workspace.SplitterWidth - spectrumHeight
                : spectrumHeight;
        }

        private void UpdateSpectrumTrack()
        {
            if (!_layoutReady) return;
            bool changing = _changingMode;
            _changingMode = true;
            try
            {
                bool collapse = _operatingMode == OperatingMode.Scan && !chkSpectrumEnabled.Checked;
                if (collapse && !_workspace.Panel2Collapsed && _showScanResults.Checked)
                    RememberScanResultsHeight();
                _workspace.Panel2Collapsed = collapse;
                UpdateScanResultsTrack();
                if (!_workspace.Panel2Collapsed) ApplyModeDistance();
                _workspace.PerformLayout();
            }
            finally { _changingMode = changing; }
        }

        private void RememberScanResultsHeight()
        {
            // Sizes measured before the window is shown would pin the results panel to a sliver.
            if (!Visible) return;
            int height = _scanGrid.GetRowHeights()[1];
            if (height > 0) _scanResultsHeight = height;
        }

        private void UpdateScanResultsTrack()
        {
            if (!_layoutReady) return;
            _scanResults.Visible = _showScanResults.Checked;
            _scanGrid.RowStyles[0].SizeType = SizeType.Percent;
            if (!_showScanResults.Checked)
            {
                _scanGrid.RowStyles[0].Height = 100;
                _scanGrid.RowStyles[1].SizeType = SizeType.Absolute;
                _scanGrid.RowStyles[1].Height = 0;
            }
            else if (_operatingMode == OperatingMode.Scan && _workspace.Panel2Collapsed && _scanResultsHeight > 0)
            {
                _scanGrid.RowStyles[0].Height = 100;
                _scanGrid.RowStyles[1].SizeType = SizeType.Absolute;
                int maximum = Math.Max(1, _scanGrid.ClientSize.Height - 200 * DeviceDpi / 96);
                _scanGrid.RowStyles[1].Height = Math.Clamp(_scanResultsHeight, 1, maximum);
            }
            else
            {
                _scanGrid.RowStyles[0].Height = 62;
                _scanGrid.RowStyles[1].SizeType = SizeType.Percent;
                _scanGrid.RowStyles[1].Height = 38;
            }
            _scanGrid.PerformLayout();
        }

        private void SetModeDistance(int value)
        {
            int distance = DashboardLayoutStore.ClampDistance(value);
            if (_operatingMode == OperatingMode.Scan) _presetLayout.ScanSplitterDistance = distance;
            else _presetLayout.ManualSplitterDistance = distance;
        }

        private void ResetModeLayout()
        {
            SetModeDistance(0);
            _changingMode = true;
            try { ApplyModeDistance(); }
            finally { _changingMode = false; }
            SavePresetLayout();
        }

        private void SavePresetLayout()
        {
            try { new DashboardLayoutStore(LayoutDirectory).Save(_presetLayout); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                MessageBox.Show(this, $"Could not save layout: {ex.Message}", "Layout",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void UpdateWorkspaceStatus()
        {
            if (_workspaceStatusLabel == null) return;
            var scanner = _scanner;
            bool locked = btnStop.Enabled && scanner?.State == ScanState.Locked;
            _workspaceStatusLabel.ForeColor = locked ? Color.Red : Color.FromArgb(150, 220, 255);
            _workspaceStatusLabel.Text = _deviceOpening ? "Opening device..."
                : !btnClose.Enabled ? "Device closed"
                : !btnStop.Enabled ? (_receiverStopped ? "Device stopped" : "Device opened")
                : scanner is { State: ScanState.Locked } ? $"{(_robotScanActive ? "Robot scan" : "Scan")} | LOCK {scanner.LockedHz / 1e6:0.0000} MHz"
                : scanner?.State == ScanState.Scanning ? (_robotScanActive ? "Robot scan running" : "Scanning")
                : "Device started";
        }

        private void FitToScreen()
        {
            var area = Screen.FromControl(this).WorkingArea;
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Top + (area.Height - Height) / 2;
            SizeWorkspace();
        }
    }
}
