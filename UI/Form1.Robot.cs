using System.Diagnostics;

namespace RandySDR
{
    // Scan Robot card: recording / transcription / classification toggles, recent clips and lockout suggestions.
    public partial class Form1
    {
        private const int RobotBandColumn = 8;
        private RobotController? _robot;
        private CardGroupBox _cardRobot = null!, _cardRobotLock = null!;
        private int _robotLockoutCount;
        private CheckBox _chkRobotRecord = null!, _chkRobotTranscribe = null!, _chkRobotClassify = null!, _chkRobotEarlySkip = null!;
        private CheckBox _chkScreener = null!;
        private Label _lblScreener = null!;
        private ComboBox _cmbRobotLockout = null!;
        private Label _lblRobotStatus = null!;
        private ListView _lstRobotClips = null!, _lstRobotLockouts = null!;
        private SplitContainer _clipWorkspace = null!;
        private TextBox _inspectorDetails = null!, _inspectorDiagnostics = null!, _inspectorDecode = null!;
        private readonly HashSet<long> _markedClips = new();
        private readonly HashSet<long> _junkClips = new();
        private readonly HashSet<string> _hiddenRobotClipColumns = new(StringComparer.Ordinal);
        private int[] _robotClipColumnWidths = Array.Empty<int>();
        private ContextMenuStrip _robotClipColumnsMenu = null!;
        private bool _changingRobotClipColumns;
        private bool _refreshingRobotLists;
        private Func<string, bool> _confirmClipDeletion = null!;
        private Action _updateClipActions = null!;
        private Action _updateLockoutActions = null!;
        private readonly System.Windows.Forms.Timer _robotTimer = new() { Interval = 500 };
        private bool _loadingRobotUi;
        private volatile bool _robotDirty = true;
        private DateTime _lastRobotLockoutRefresh = DateTime.MinValue;
        private string? _robotError;

        private void BuildRobotCard()
        {
            try
            {
                var config = RobotConfig.Load();
                _robot = new RobotController(config, new RobotStore(Path.Combine(LayoutDirectory, "robot.db")),
                    () => _scanner?.CurrentStepHz ?? _scanSettings.StepKHz * 1000.0);
                _robot.SetModeProvider(() => GetDemodulationMode().ToString());
                _robot.Changed += () => _robotDirty = true;
                _robot.Logger.EntryAdded += (_, entry) =>
                {
                    if (entry.Message.StartsWith("Automatically skipped ", StringComparison.Ordinal)) _robotDirty = true;
                };
            }
            catch (Exception ex)
            {
                _robot = null;
                _robotError = "Robot unavailable: " + ex.Message;
                Debug.WriteLine("Robot disabled: " + ex.Message);
            }

            _chkRobotRecord = new CheckBox { Text = "Record signals", AutoSize = true };
            _chkRobotTranscribe = new CheckBox { Text = "Transcribe (Whisper)", AutoSize = true };
            _chkRobotClassify = new CheckBox { Text = "Classify (Ollama)", AutoSize = true };
            _chkRobotEarlySkip = new CheckBox { Text = "Early-skip dead carriers", AutoSize = true };
            _chkScreener = new CheckBox { Text = "ScreenerBot (next lock)", AutoSize = true };
            var screenerSettings = NewButton("ScreenerBot settings");
            _lblScreener = new Label { Text = "ScreenerBot off", AutoSize = true, Margin = new Padding(3, 2, 24, 2) };
            _cmbRobotLockout = NewCombo(new[] { "Off", "Suggest only", "Auto lockout" });
            _cmbRobotLockout.Width = 170 * DeviceDpi / 96;
            _lblRobotStatus = new Label { Text = _robotError ?? "Robot idle", AutoSize = true, ForeColor = Color.Gray, Margin = new Padding(3, 2, 3, 2) };
            var lockoutLabel = new Label { Text = "Lockout:", AutoSize = true, Margin = new Padding(3, 0, 3, 0) };
            foreach (var check in new[] { _chkRobotRecord, _chkRobotTranscribe, _chkRobotClassify, _chkRobotEarlySkip, _chkScreener })
                check.Margin = new Padding(3, 2, 14, 2);
            var lockoutField = CompactRow(lockoutLabel, _cmbRobotLockout);
            lockoutField.Dock = DockStyle.None;
            lockoutField.WrapContents = false;
            var flags = CompactRow(_chkRobotRecord, _chkRobotTranscribe, _chkRobotClassify, _chkRobotEarlySkip,
                _chkScreener, lockoutField, screenerSettings);
            var status = CompactRow(_lblScreener, _lblRobotStatus);
            _chkScreener.CheckedChanged += (_, _) =>
            {
                if (_robot != null) _robot.ScreenerEnabled = _chkScreener.Checked;
            };
            _chkScreener.Checked = true;
            screenerSettings.Click += (_, _) =>
            {
                if (_robot == null) return;
                using var settings = new ScreenerSettingsForm(_robot);
                settings.ShowDialog(this);
            };

            _lstRobotClips = NewRobotList(true, "Mark", 55, "Time", 80, "MHz", 90, "Class", 80, "Sec", 50, "Status", 120, "Category", 100, "Urgency", 70, "Band / Use", 165, "Transcript", 240, "Signal kind", 110, "Digital decode", 220, "Clues", 170);
            string[] columnKeys = { "mark", "time", "frequency", "class", "duration", "status", "category",
                "urgency", "band", "transcript", "signalKind", "digitalDecode", "clues" };
            _robotClipColumnWidths = new int[_lstRobotClips.Columns.Count];
            _robotClipColumnsMenu = new ContextMenuStrip { Name = "recentClipColumnsMenu" };
            for (int i = 0; i < _lstRobotClips.Columns.Count; i++)
            {
                var column = _lstRobotClips.Columns[i];
                column.Name = columnKeys[i];
                _robotClipColumnWidths[i] = column.Width;
                var menuItem = new ToolStripMenuItem(column.Text) { Name = column.Name, Checked = true };
                menuItem.Click += (_, _) => SetRobotColumnVisible(column, !menuItem.Checked);
                _robotClipColumnsMenu.Items.Add(menuItem);
            }
            _robotClipColumnsMenu.Items.Add(new ToolStripSeparator());
            _robotClipColumnsMenu.Items.Add("Show all", null, (_, _) =>
            {
                _hiddenRobotClipColumns.Clear();
                ApplyRobotColumnWidths();
                SaveRobotColumnVisibility();
            });
            _lstRobotClips.ShowItemToolTips = true;
            _lstRobotClips.ColumnWidthChanging += (_, e) =>
            {
                if (!_changingRobotClipColumns && _lstRobotClips.Columns[e.ColumnIndex].Name is string key
                    && _hiddenRobotClipColumns.Contains(key))
                {
                    e.Cancel = true;
                    e.NewWidth = 0;
                }
            };
            _lstRobotClips.ColumnWidthChanged += (_, e) =>
            {
                if (!_changingRobotClipColumns && _lstRobotClips.Columns[e.ColumnIndex].Width > 0)
                    _robotClipColumnWidths[e.ColumnIndex] = _lstRobotClips.Columns[e.ColumnIndex].Width;
                if (e.ColumnIndex == RobotBandColumn) UpdateRobotBandLabels();
            };
            _lstRobotClips.FontChanged += (_, _) => UpdateRobotBandLabels();
            _lstRobotLockouts = NewRobotList(false, "MHz", 80, "Status", 80, "Reason", 400);
            var btnPlay = NewButton("Play");
            var btnStar = NewButton("Star");
            var btnWrong = NewButton("Wrong");
            var btnRedo = NewButton("Re-run AI");
            var btnDelete = NewButton("Delete selected");
            var btnDeleteJunk = NewButton("Delete junk");
            var btnDeleteAll = NewButton("Delete all clips");
            var btnOpen = NewButton("Open folder");
            var btnAccept = NewButton("Accept");
            var btnRestore = NewButton("Restore");
            var btnMarkDelete = NewButton("Mark selected");
            var btnUnmarkDelete = NewButton("Unmark selected");
            var btnClearAllMarks = NewButton("Clear marks");

            var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            _clipWorkspace = new SplitContainer
            {
                Name = "clipWorkspace", Dock = DockStyle.Fill, Size = new Size(800, 300),
                SplitterWidth = 6, Panel1MinSize = 160, Panel2MinSize = 160, SplitterDistance = 500
            };
            _clipWorkspace.Panel1.Controls.Add(_lstRobotClips);
            var inspector = new TabControl { Name = "clipInspector", Dock = DockStyle.Fill };
            _inspectorDetails = AddInspectorTab(inspector, "Clip details", "inspectorDetails");
            _inspectorDiagnostics = AddInspectorTab(inspector, "Skip / Lockout", "inspectorDiagnostics");
            _inspectorDecode = AddInspectorTab(inspector, "Decode / Metadata", "inspectorDecode");
            _clipWorkspace.Panel2.Controls.Add(inspector);
            _clipWorkspace.Panel2Collapsed = true;
            var btnDeleteMarked = NewButton("Delete marked");
            btnDelete.Margin = new Padding(16, 2, 8, 2);
            // Bottom row manages marks and deletion; the top row acts on the selected clip.
            var clipsSection = ListSection(null, _clipWorkspace, btnMarkDelete, btnUnmarkDelete, btnClearAllMarks, btnDeleteMarked,
                btnDelete, btnDeleteJunk, btnDeleteAll);
            clipsSection.Name = "clipsSection";
            clipsSection.Margin = Padding.Empty;
            clipsSection.Controls.RemoveAt(0);
            var clipHeader = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = Padding.Empty };
            var btnDetails = NewButton("View details");
            btnDetails.Enabled = false;
            var btnColumns = NewButton("Columns...");
            btnColumns.Name = "recentClipColumns";
            btnColumns.AccessibleName = "Choose recent clip columns";
            btnColumns.Click += (_, _) => _robotClipColumnsMenu.Show(btnColumns, new Point(0, btnColumns.Height));
            btnColumns.Disposed += (_, _) => _robotClipColumnsMenu.Dispose();
            var btnInspector = NewButton("Inspector ▸");
            btnInspector.Name = "toggleInspector";
            btnInspector.AccessibleName = "Toggle clip inspector";
            btnInspector.Click += (_, _) =>
            {
                _clipWorkspace.Panel2Collapsed = !_clipWorkspace.Panel2Collapsed;
                if (!_clipWorkspace.Panel2Collapsed)
                    _clipWorkspace.SplitterDistance = PanelLayoutEngine.ClampSplitterDistance(
                        _clipWorkspace.ClientSize.Width - 280 * DeviceDpi / 96, _clipWorkspace.ClientSize.Width,
                        _clipWorkspace.SplitterWidth, _clipWorkspace.Panel1MinSize, _clipWorkspace.Panel2MinSize);
                btnInspector.Text = _clipWorkspace.Panel2Collapsed ? "Inspector ▸" : "Inspector ◂";
                UpdateClipInspector();
            };
            btnOpen.Margin = new Padding(16, 2, 8, 2);
            btnInspector.Margin = new Padding(16, 2, 8, 2);
            clipHeader.Controls.AddRange(new Control[] { btnPlay, btnDetails, btnStar, btnWrong, btnRedo, btnInspector, btnColumns, btnOpen });
            clipsSection.Controls.Add(clipHeader, 0, 0);
            var lockSection = ListSection("Automatic skips and suggestions (Restore to scan again)", _lstRobotLockouts, btnAccept, btnRestore);
            _cardRobotLock = AddScanCard("Robot Lockouts", lockSection, 25);
            foreach (var c in new Control[] { flags, status, clipsSection })
            {
                c.Dock = DockStyle.Fill;
                layout.Controls.Add(c);
            }
            _cardRobot = AddScanCard("Scan Robot", layout, 50);

            _loadingRobotUi = true;
            if (_robot != null)
            {
                var c = _robot.Config;
                _chkRobotRecord.Checked = c.RecordClips;
                _chkRobotTranscribe.Checked = c.Transcribe;
                _chkRobotClassify.Checked = c.Classify;
                _chkRobotEarlySkip.Checked = c.EarlySkip;
                _cmbRobotLockout.SelectedIndex = (int)c.LockoutMode;
            }
            else
            {
                _cardRobot.Enabled = _cardRobotLock.Enabled = false;
                _cmbRobotLockout.SelectedIndex = 0;
            }
            _loadingRobotUi = false;

            void Changed(object? s, EventArgs e)
            {
                if (_loadingRobotUi || _robot == null) return;
                var c = _robot.Config;
                c.RecordClips = _chkRobotRecord.Checked;
                c.Transcribe = _chkRobotTranscribe.Checked;
                c.Classify = _chkRobotClassify.Checked;
                c.EarlySkip = _chkRobotEarlySkip.Checked;
                c.LockoutMode = (AutoLockoutMode)_cmbRobotLockout.SelectedIndex;
                c.Save();
                _robot.ApplyConfig();
                _robot.RefreshLockoutCache();
            }
            _chkRobotRecord.CheckedChanged += Changed;
            _chkRobotTranscribe.CheckedChanged += Changed;
            _chkRobotClassify.CheckedChanged += Changed;
            _chkRobotEarlySkip.CheckedChanged += Changed;
            _cmbRobotLockout.SelectedIndexChanged += Changed;

            long? SelClip() => _lstRobotClips.SelectedItems.Count > 0 ? (long)_lstRobotClips.SelectedItems[0].Tag! : null;
            List<long> SelClips() => _lstRobotClips.SelectedItems.Cast<ListViewItem>().Select(i => (long)i.Tag!).ToList();
            long? SelLock() => _lstRobotLockouts.SelectedItems.Count > 0 ? (long)_lstRobotLockouts.SelectedItems[0].Tag! : null;
            void ShowClipDetails(long id)
            {
                var clip = _robot?.Store.GetClip(id);
                if (clip == null || clip.Deleted)
                {
                    MessageBox.Show(this, "This clip is no longer available.", "Clip details", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                using var details = new ClipDetailsForm(clip);
                details.ShowDialog(this);
            }
            btnDetails.Click += (_, _) => { if (_lstRobotClips.SelectedItems.Count == 1 && SelClip() is long id) ShowClipDetails(id); };
            _lstRobotClips.MouseDoubleClick += (_, e) =>
            {
                if (e.Button == MouseButtons.Left && _lstRobotClips.GetItemAt(e.X, e.Y)?.Tag is long id) ShowClipDetails(id);
            };
            _lstRobotClips.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter && _lstRobotClips.SelectedItems.Count == 1 && SelClip() is long id)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    ShowClipDetails(id);
                }
            };
            _confirmClipDeletion = message => MessageBox.Show(this, message, "Delete clips",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

            void DeleteIds(List<long> ids, string what, bool junkOnly = false, bool all = false)
            {
                if (ids.Count == 0 || _robot == null) return;
                string message = all
                    ? $"Delete all {ids.Count} clips from the log and permanently delete their audio files, including starred and queued clips? Clip history is retained. Clips added while this dialog is open or afterward are not included."
                    : $"Permanently delete the audio for {ids.Count} {what}? Clip history is retained.";
                if (!_confirmClipDeletion(message)) return;
                var errors = new List<string>();
                int skipped = 0;
                foreach (var id in ids)
                {
                    try
                    {
                        if (junkOnly && (_robot.Store.GetClip(id) is not { Deleted: false } clip || !IsDeletableJunk(clip)))
                        {
                            skipped++;
                            continue;
                        }
                        _robot.DeleteClip(id);
                        _markedClips.Remove(id);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                        or NotSupportedException or System.Security.SecurityException or Microsoft.Data.Sqlite.SqliteException)
                    {
                        errors.Add($"Clip {id}: {ex.Message}");
                    }
                }
                RefreshRobotLists();
                if (errors.Count > 0)
                    MessageBox.Show(this, "Some clips could not be deleted:\n" + string.Join("\n", errors),
                        "Delete clips", MessageBoxButtons.OK, MessageBoxIcon.Error);
                if (skipped > 0)
                    MessageBox.Show(this, $"{skipped} clips were no longer eligible for Delete junk and were kept.",
                        "Delete clips", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            btnPlay.Click += (_, _) =>
            {
                if (SelClip() is long id && _robot?.Store.GetClip(id) is { } clip && File.Exists(clip.Path))
                    try { Process.Start(new ProcessStartInfo(clip.Path) { UseShellExecute = true }); } catch { }
            };
            btnStar.Click += (_, _) => { foreach (var id in SelClips()) _robot?.SetStar(id, true); };
            btnWrong.Click += (_, _) => { foreach (var id in SelClips()) _robot?.MarkWrong(id); };
            btnRedo.Click += (_, _) => { foreach (var id in SelClips()) _robot?.Reprocess(id); };
            btnDelete.Click += (_, _) => DeleteIds(SelClips(), "selected clips");
            btnDeleteJunk.Click += (_, _) =>
                DeleteIds(_robot?.Store.RecentClips(100)
                    .Where(IsDeletableJunk)
                    .Select(c => c.Id).ToList() ?? new List<long>(), "visible carrier/tone/noise clips", junkOnly: true);
            btnDeleteAll.Click += (_, _) =>
            {
                if (_robot == null) return;
                try { DeleteIds(_robot.Store.AllClipIds(), "clips", all: true); }
                catch (Microsoft.Data.Sqlite.SqliteException ex)
                {
                    MessageBox.Show(this, "Could not load clips for deletion: " + ex.Message,
                        "Delete clips", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
            var clipTip = new ToolTip();
            clipTip.SetToolTip(_lstRobotClips, "Select rows with Ctrl or Shift, or check the Mark boxes to delete marked clips.");
            clipTip.SetToolTip(btnDeleteJunk, "Delete visible unstarred carrier, tone and noise clips without accepted transcripts or pending/failed AI, including flagged transcript junk. Digital kinds are kept.");
            clipTip.SetToolTip(btnDeleteAll, "Delete every clip in the log, including clips not shown, starred clips and queued clips.");
            btnDeleteMarked.Click += (_, _) => DeleteIds(_lstRobotClips.Items.Cast<ListViewItem>()
                .Where(i => i.Checked).Select(i => (long)i.Tag!).ToList(), "marked clips");
            
            btnMarkDelete.Click += (_, _) =>
            {
                foreach (var id in SelClips())
                {
                    var item = _lstRobotClips.Items.Cast<ListViewItem>().FirstOrDefault(i => (long)i.Tag! == id);
                    if (item != null) item.Checked = true;
                }
            };
            
            btnUnmarkDelete.Click += (_, _) =>
            {
                foreach (var id in SelClips())
                {
                    var item = _lstRobotClips.Items.Cast<ListViewItem>().FirstOrDefault(i => (long)i.Tag! == id);
                    if (item != null) item.Checked = false;
                }
            };
            
            btnClearAllMarks.Click += (_, _) =>
            {
                foreach (ListViewItem item in _lstRobotClips.Items) item.Checked = false;
            };
            _updateClipActions = () =>
            {
                int selected = _lstRobotClips.SelectedItems.Count;
                bool marked = _lstRobotClips.Items.Cast<ListViewItem>().Any(item => item.Checked);
                btnDetails.Enabled = btnPlay.Enabled = selected == 1;
                btnStar.Enabled = btnWrong.Enabled = btnRedo.Enabled = btnDelete.Enabled
                    = btnMarkDelete.Enabled = btnUnmarkDelete.Enabled = selected > 0;
                btnDeleteMarked.Enabled = btnClearAllMarks.Enabled = marked;
                btnDeleteJunk.Enabled = _junkClips.Count > 0;
                btnDeleteAll.Enabled = _lstRobotClips.Items.Count > 0;
            };
            _lstRobotClips.SelectedIndexChanged += (_, _) =>
            {
                _updateClipActions();
                if (!_refreshingRobotLists) UpdateClipInspector();
            };
            _lstRobotClips.ItemChecked += (_, _) => _updateClipActions();
            _updateClipActions();
            // Add sorting on column click (skip delete checkbox column)
            _lstRobotClips.ColumnClick += (_, e) =>
            {
                var col = e.Column;
                if (col == 0) return; // Skip delete checkbox column
                
                // Toggle sort direction: if same column, reverse; otherwise start ascending
                var currentSort = _lstRobotClips.Tag as (int Column, SortOrder Order)?;
                SortOrder newOrder;
                if (currentSort.HasValue && currentSort.Value.Column == col)
                {
                    newOrder = currentSort.Value.Order == SortOrder.Ascending ? SortOrder.Descending : SortOrder.Ascending;
                }
                else
                {
                    newOrder = SortOrder.Ascending;
                }
                
                _lstRobotClips.ListViewItemSorter = new ListViewItemComparer(col, newOrder);
                _lstRobotClips.Sort();
                _lstRobotClips.Tag = (col, newOrder); // Store current sort column and order
            };

            // Enhanced keyboard shortcuts for selection and deletion
            _lstRobotClips.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Delete)
                {
                    var selectedIds = SelClips();
                    if (selectedIds.Count > 0)
                    {
                        DeleteIds(selectedIds, "selected clips");
                        e.Handled = true;
                        e.SuppressKeyPress = true;
                    }
                }
                else if (e.Control && e.KeyCode == Keys.A)
                {
                    foreach (ListViewItem i in _lstRobotClips.Items) i.Selected = true;
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                }
                else if (e.Control && e.KeyCode == Keys.D)
                {
                    // Select all clips with same category as first selection
                    if (_lstRobotClips.SelectedItems.Count > 0)
                    {
                        var firstCategory = _lstRobotClips.SelectedItems[0].SubItems[6].Text;
                        foreach (ListViewItem item in _lstRobotClips.Items)
                        {
                            if (item.SubItems[6].Text == firstCategory)
                                item.Selected = true;
                        }
                    }
                    e.Handled = true;
                }
            };

            _lstRobotClips.ItemChecked += (_, e) =>
            {
                if (!_refreshingRobotLists && e.Item.Tag is long id)
                {
                    if (e.Item.Checked) _markedClips.Add(id);
                    else _markedClips.Remove(id);
                }
            };

            // Context menu for right-click actions
            var contextMenu = new ContextMenuStrip();
            contextMenu.Items.Add("Select all", null, (s, e) =>
            {
                foreach (ListViewItem item in _lstRobotClips.Items) item.Selected = true;
            });
            contextMenu.Items.Add("Select none", null, (s, e) =>
            {
                foreach (ListViewItem item in _lstRobotClips.Items) item.Selected = false;
            });
            contextMenu.Items.Add("Select same category", null, (s, e) =>
            {
                if (_lstRobotClips.SelectedItems.Count > 0)
                {
                    var firstCategory = _lstRobotClips.SelectedItems[0].SubItems[6].Text;
                    foreach (ListViewItem item in _lstRobotClips.Items)
                    {
                        if (item.SubItems[6].Text == firstCategory)
                            item.Selected = true;
                    }
                }
            });
            var separator1 = new ToolStripSeparator();
            contextMenu.Items.Add(separator1);
            contextMenu.Items.Add("Toggle marks on selected", null, (s, e) =>
            {
                foreach (ListViewItem item in _lstRobotClips.SelectedItems)
                {
                    item.Checked = !item.Checked;
                }
            });
            var separator2 = new ToolStripSeparator();
            contextMenu.Items.Add(separator2);
            var deleteItem = new ToolStripMenuItem("Delete selected", null, (s, e) =>
            {
                DeleteIds(SelClips(), "selected clips");
            });
            deleteItem.ShortcutKeys = Keys.Delete;
            contextMenu.Items.Add(deleteItem);
            _lstRobotClips.ContextMenuStrip = contextMenu;

            btnOpen.Click += (_, _) =>
            {
                if (_robot == null) return;
                try { Directory.CreateDirectory(_robot.Config.ClipFolder); Process.Start("explorer.exe", _robot.Config.ClipFolder); } catch { }
            };
            btnAccept.Click += (_, _) => { if (SelLock() is long id) _robot?.AcceptSuggestion(id); };
            btnRestore.Click += (_, _) => { if (SelLock() is long id) _robot?.RestoreLockout(id); };
            _updateLockoutActions = () =>
            {
                var selected = _lstRobotLockouts.SelectedItems.Cast<ListViewItem>().FirstOrDefault();
                btnAccept.Enabled = selected != null && selected.SubItems[1].Text == "suggested";
                btnRestore.Enabled = selected != null;
            };
            _lstRobotLockouts.SelectedIndexChanged += (_, _) => _updateLockoutActions();
            _updateLockoutActions();
            UpdateClipInspector();

            _robotTimer.Tick += (_, _) => RobotTick();
            _robotTimer.Start();
        }

        private void OpenRobotSettings()
        {
            if (_robot == null)
            {
                MessageBox.Show(this, "The scan robot is unavailable, so there are no settings to edit.", "Settings", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using var dlg = new RobotSettingsForm(_robot);
            dlg.ShowDialog(this);
        }

        private void ApplyRobotColumnVisibility()
        {
            _hiddenRobotClipColumns.Clear();
            _hiddenRobotClipColumns.UnionWith(_presetLayout.HiddenRecentClipColumns ?? Array.Empty<string>());
            ApplyRobotColumnWidths();
        }

        private void SetRobotColumnVisible(ColumnHeader column, bool visible)
        {
            string key = column.Name ?? throw new InvalidOperationException("Recent clip column has no name.");
            if (visible) _hiddenRobotClipColumns.Remove(key);
            else _hiddenRobotClipColumns.Add(key);
            ApplyRobotColumnWidths();
            SaveRobotColumnVisibility();
        }

        private void ApplyRobotColumnWidths()
        {
            _changingRobotClipColumns = true;
            try
            {
                for (int i = 0; i < _lstRobotClips.Columns.Count; i++)
                {
                    var column = _lstRobotClips.Columns[i];
                    bool visible = column.Name is not string key || !_hiddenRobotClipColumns.Contains(key);
                    column.Width = visible ? _robotClipColumnWidths[i] : 0;
                    ((ToolStripMenuItem)_robotClipColumnsMenu.Items[i]).Checked = visible;
                }
            }
            finally { _changingRobotClipColumns = false; }
        }

        private void SaveRobotColumnVisibility()
        {
            _presetLayout.HiddenRecentClipColumns = _hiddenRobotClipColumns.ToArray();
            SavePresetLayout();
        }

        private static ListView NewRobotList(bool multi, params object[] cols)
        {
            var lv = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = multi, HideSelection = false, Margin = new Padding(0, 4, 0, 4), CheckBoxes = multi };
            for (int i = 0; i < cols.Length; i += 2) lv.Columns.Add((string)cols[i], (int)cols[i + 1]);
            return lv;
        }

        private static TextBox AddInspectorTab(TabControl tabs, string title, string name)
        {
            var page = new TabPage(title) { BackColor = CardGroupBox.CardColor };
            var text = new TextBox
            {
                Name = name, AccessibleName = title, Dock = DockStyle.Fill, Multiline = true,
                ReadOnly = true, ScrollBars = ScrollBars.Vertical
            };
            page.Controls.Add(text);
            tabs.TabPages.Add(page);
            return text;
        }

        private void UpdateClipInspector()
        {
            if (_inspectorDetails == null) return;
            string skips = _robot == null ? "" : string.Join("\r\n", _robot.Logger.GetLast(100)
                .Where(e => e.Message.StartsWith("Automatically skipped ", StringComparison.Ordinal))
                .Take(5).Select(e => $"{AppTime.ToEastern(e.Timestamp):g}: {e.Message} - {e.Details}"));
            string recentSkips = "\r\n\r\nRecent skips:\r\n" + (skips.Length == 0 ? "None in recent log." : skips);
            var selected = _lstRobotClips.SelectedItems.Cast<ListViewItem>().FirstOrDefault();
            var clip = selected?.Tag is long id ? _robot?.Store.GetClip(id) : null;
            if (clip == null || clip.Deleted)
            {
                _inspectorDetails.Text = "Select a clip to inspect.";
                _inspectorDiagnostics.Text = "Select a clip to see lockout diagnostics." + recentSkips;
                _inspectorDecode.Text = "No decode metadata available.";
                return;
            }
            _inspectorDetails.Text = $"{AppTime.ToEastern(clip.StartUtc):g}\r\n{clip.Hz / 1e6:0.0000} MHz | {clip.Mode} | {clip.BandContext}\r\n" +
                $"{clip.Class} | {clip.DurationSec:0.0} s | {clip.Status}\r\n\r\nSummary: {clip.Summary}\r\n\r\nTranscript: {clip.Transcript}" +
                (clip.RejectedTranscript == null ? "" : $"\r\n\r\nFlagged transcript: {clip.RejectedTranscript}");
            var lockouts = _robot!.Store.Lockouts("suggested", "active").Where(l => l.Key == clip.Key).ToList();
            _inspectorDiagnostics.Text = $"End reason: {clip.EndReason}\r\nLockout ID: {clip.LockoutId?.ToString() ?? "none"}\r\n" +
                (lockouts.Count == 0 ? "No active or suggested lockouts." :
                    string.Join("\r\n", lockouts.Select(l => $"{l.Status}: {l.Reason} (until {AppTime.ToEastern(l.ExpiresUtc):g})"))) + recentSkips;
            SidecarDiagnostic? diagnostic = _robot.Logger.GetLastSidecarDiagnostic(clip.Id);
            string classifier = clip.SignalClassifierConfidence is double confidence
                ? $"{clip.ClassifierSignalKind?.ToString() ?? "unknown"} {confidence:P0}" +
                  (clip.ClassifierSignalKind == SignalKind.DigitalVoice && confidence < 0.6
                      ? " (low-confidence heuristic; possible interference)" : "")
                : "not available";
            string diagnostics = diagnostic == null
                ? "No recent sidecar diagnostic in memory."
                : $"Outcome: {diagnostic.Outcome} | Route: {diagnostic.Route} | Profile: {diagnostic.Profile?.ToString() ?? "none"}\r\n" +
                  $"Elapsed: {diagnostic.ElapsedMilliseconds} ms | Exit: {diagnostic.ExitCode?.ToString() ?? "not started"} | Timeout: {diagnostic.TimedOut}\r\n" +
                  $"Executable: {diagnostic.ExecutablePath ?? "not available"}\r\n" +
                  $"Arguments: {System.Text.Json.JsonSerializer.Serialize(diagnostic.Arguments)}\r\n" +
                  $"Reason: {diagnostic.Reason ?? "none"}\r\n" +
                  $"Stdout tail:\r\n{diagnostic.StdoutTail}\r\nStderr tail:\r\n{diagnostic.StderrTail}";
            _inspectorDecode.Text = $"Signal kind: {clip.SignalKind?.ToString() ?? "not available"}\r\n" +
                $"Clues: {(string.IsNullOrEmpty(clip.Clues) ? "none" : clip.Clues)}\r\n" +
                $"Classifier: {classifier} | Clip duration: {clip.DurationSec:0.##} s\r\nProtocol / encryption / decode result:\r\n" +
                (clip.DecodeSummary ?? "No decode metadata available.") + "\r\n\r\nLast sidecar diagnostic:\r\n" + diagnostics +
                $"\r\n\r\nFull diagnostic log: {_robot.Logger.LogFilePath}";
        }

        private static string TruncateRobotBandLabel(string text, Font font, int columnWidth)
        {
            int width = Math.Max(0, columnWidth - 12);
            int Measure(string value) => TextRenderer.MeasureText(value, font, Size.Empty,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            if (Measure(text) <= width) return text;
            const string ellipsis = "…";
            if (Measure(ellipsis) > width) return "";
            int low = 0, high = text.Length;
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                if (Measure(text.Substring(0, mid) + ellipsis) <= width) low = mid;
                else high = mid - 1;
            }
            return text.Substring(0, low) + ellipsis;
        }

        private void UpdateRobotBandLabels()
        {
            if (_lstRobotClips.Columns.Count <= RobotBandColumn) return;
            foreach (ListViewItem item in _lstRobotClips.Items)
                item.SubItems[RobotBandColumn].Text = TruncateRobotBandLabel(
                    item.ToolTipText, _lstRobotClips.Font, _lstRobotClips.Columns[RobotBandColumn].Width);
        }

        private static bool IsDeletableJunk(ClipRow clip) =>
            !clip.Starred && clip.SignalKind is not (SignalKind.DigitalVoice or SignalKind.DataBurst)
            && clip.Transcript.Length == 0 && (clip.Class is "CARRIER" or "TONE" or "NOISE")
            && clip.Status is not ("ai-queued" or "ai-queue-full" or "ai-failed" or "audio-unavailable");

        private static string RobotClipStatus(ClipRow clip) =>
            clip.Status switch
            {
                "decoded" => "Decoded",
                "decoded-encrypted" => "Encrypted",
                "decode-unavailable" => "WAV saved (no decoder)",
                "decode-failed" => "Decode failed",
                "decode-timeout" => "Timed out",
                "decode-unsupported" => "Unsupported input",
                "decode-no-result" => "No decode result",
                "decode-partial-sync" => "Partial sync",
                "decode-low-confidence" => "Skipped: low confidence",
                "transcription-skipped" => clip.SignalKind switch
                {
                    SignalKind.DataBurst => "Skipped: burst",
                    SignalKind.CarrierSpur => "Skipped: carrier",
                    SignalKind.Noise => "Skipped: noise",
                    _ => "Skipped: non-voice"
                },
                _ => clip.Status
            };

        private void RobotTick()
        {
            if (_robot == null) return;
            if (DateTime.UtcNow - _lastRobotLockoutRefresh >= TimeSpan.FromMinutes(1))
            {
                _lastRobotLockoutRefresh = DateTime.UtcNow;
                _robot.RefreshLockoutCache();
                _robotDirty = true;
            }
            if (_robotScanActive && _scanner is { State: ScanState.Locked }
                && _robot.Recorder.TryRejectScreened(out string? reason))
            {
                _robot.LogAutomaticSkip(_scanner.LockedHz, "screened-" + reason);
                _scanner.ResumeAfterAutomaticSkip();
                _lblScreener.Text = "ScreenerBot filtered: " + reason;
            }
            else if (_robotScanActive && _scanner is { State: ScanState.Locked })
            {
                // A channel that carries speech is not a repeat offender; its next skip starts at the short wait.
                if (_robot.Recorder.HeardSpeech) _scanner.ForgetSkips(_scanner.LockedHz);
                if (_robot.AutoReleaseReason is { } why)
                {
                    _robot.LogAutomaticSkip(_scanner.LockedHz, why);
                    _robot.EndRecording("early-skip");
                    if (why == "max-dwell") _scanner.ResumeAfterMaxDwell();
                    else _scanner.ResumeAfterAutomaticSkip();
                }
            }

            while (_robot.TryTakeDigitalVoiceChannel(out double digitalHz)) _scanner?.ForgetSkips(digitalHz);

            var r = _robot.Recorder;
            if (r.ScreeningStatus is { } screening)
                _lblScreener.Text = "ScreenerBot: " + screening;
            else if (!_robot.ScreenerEnabled && !r.IsRecording)
                _lblScreener.Text = "ScreenerBot off";
            else if (_robot.ScreenerEnabled && !_robot.Config.RecordClips)
                _lblScreener.Text = "ScreenerBot needs Record signals";
            else if (_robot.ScreenerEnabled && (!double.IsFinite(_robot.Config.ScreenerSeconds) || _robot.Config.ScreenerSeconds is < 4 or > 30))
                _lblScreener.Text = "ScreenerBot: invalid duration; check settings";
            else if (_robot.ScreenerEnabled && !_robotScanActive)
                _lblScreener.Text = "ScreenerBot ready for robot scan";
            string state = r.IsWriting ? $"REC {r.LockOpenSeconds:F0}s" : r.IsRecording ? "waiting for audio" : "idle";
            string disk = "";
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(_robot.Config.ClipFolder));
                if (root != null) disk = $" | disk {new DriveInfo(root).AvailableFreeSpace / 1e9:F0} GB free";
            }
            catch { }
            string whisperStatus = _robot.Whisper.Status;
            string aiStatus = whisperStatus.StartsWith("Downloading ", StringComparison.Ordinal) ||
                              whisperStatus is "Loading Whisper model..." or "Transcribing..."
                ? whisperStatus : _robot.AiStatus;
            string ai = string.IsNullOrEmpty(aiStatus) ? "" : " | " + aiStatus;
            string err = r.LastError is { Length: > 0 } e ? " | " + e : "";
            string discardError = r.DiscardError is { Length: > 0 } d ? " | " + d : "";
            string lost = _robot.LostAnalysisClips > 0 ? $" | unindexed clips {_robot.LostAnalysisClips}" : "";
            _lblRobotStatus.Text = $"{state} | dropped {r.DroppedBlocks} | AI queue {_robot.AiBacklog}{lost}{disk}{ai}{err}{discardError}" +
                (_robotError == null ? "" : " | " + _robotError);
            _lblRobotStatus.ForeColor = r.IsWriting || r.DiscardError != null ? Color.Firebrick : Color.Gray;

            if (!_robotDirty) return;
            _robotDirty = false;
            RefreshRobotLists();
        }

        private void RefreshRobotLists()
        {
            if (_robot == null) return;
            try
            {
                var clips = _robot.Store.RecentClips(100);
                var lockouts = _robot.Store.Lockouts("suggested", "active");
                var selClips = _lstRobotClips.SelectedItems.Cast<ListViewItem>().Select(i => (long)i.Tag!).ToHashSet();
                _junkClips.Clear();
                _junkClips.UnionWith(clips.Where(IsDeletableJunk).Select(c => c.Id));
                _markedClips.IntersectWith(clips.Select(c => c.Id));
                _refreshingRobotLists = true;
                _lstRobotClips.BeginUpdate();
                try
                {
                    _lstRobotClips.Items.Clear();
                    foreach (var c in clips)
                    {
                        var item = new ListViewItem(new[]
                        {
                            "", AppTime.ToEastern(c.StartUtc).ToString("HH:mm:ss"), (c.Hz / 1e6).ToString("0.0000"),
                            (c.Starred ? "* " : "") + c.Class, c.DurationSec.ToString("0"), RobotClipStatus(c),
                            c.Category, c.Urgency.ToString(), TruncateRobotBandLabel(c.BandContext, _lstRobotClips.Font,
                                _lstRobotClips.Columns[RobotBandColumn].Width), c.Transcript, c.SignalKind?.ToString() ?? "—",
                            c.DecodeSummary ?? "—", c.Clues ?? ""
                        }) { Tag = c.Id, ToolTipText = c.BandContext };
                        _lstRobotClips.Items.Add(item);
                        item.Checked = _markedClips.Contains(c.Id);
                        item.Selected = selClips.Contains(c.Id);
                    }
                }
                finally
                {
                    _lstRobotClips.EndUpdate();
                    _refreshingRobotLists = false;
                }
                _updateClipActions();

                long? selLock = _lstRobotLockouts.SelectedItems.Count > 0 ? (long)_lstRobotLockouts.SelectedItems[0].Tag! : null;
                _lstRobotLockouts.BeginUpdate();
                try
                {
                    _lstRobotLockouts.Items.Clear();
                    foreach (var l in lockouts)
                    {
                        var item = new ListViewItem(new[] { (l.Hz / 1e6).ToString("0.0000"), l.Status, l.Reason }) { Tag = l.Id };
                        _lstRobotLockouts.Items.Add(item);
                        item.Selected = l.Id == selLock;
                    }
                }
                finally { _lstRobotLockouts.EndUpdate(); }
                _robotLockoutCount = lockouts.Count(l => l.Status == "active");
                int suggested = lockouts.Count - _robotLockoutCount;
                _cardRobotLock.BadgeText = suggested > 0 ? $"{_robotLockoutCount} ACTIVE / {suggested} SUGGESTED"
                    : $"{_robotLockoutCount} ACTIVE";
                UpdateLockoutTabTitle();
                _updateLockoutActions();
                UpdateClipInspector();
                _robotError = null;
            }
            catch (Exception ex)
            {
                _robotError = "Robot list refresh failed: " + ex.Message;
                _lblRobotStatus.Text = _robotError;
                _robot.Logger.LogError("RobotController", "Robot list refresh failed", ex.Message);
            }
        }

        // Custom comparer for ListView sorting
        private class ListViewItemComparer : System.Collections.IComparer
        {
            private readonly int _column;
            private readonly SortOrder _order;

            public ListViewItemComparer(int column, SortOrder order)
            {
                _column = column;
                _order = order;
            }

            public int Compare(object? x, object? y)
            {
                if (x is ListViewItem lx && y is ListViewItem ly)
                {
                    string text1 = _column == RobotBandColumn ? lx.ToolTipText : _column > 0 ? lx.SubItems[_column].Text : lx.Text;
                    string text2 = _column == RobotBandColumn ? ly.ToolTipText : _column > 0 ? ly.SubItems[_column].Text : ly.Text;

                    // Try parsing as double for numeric sorting (frequency, duration)
                    if (double.TryParse(text1, out double val1) && double.TryParse(text2, out double val2))
                    {
                        return _order == SortOrder.Ascending ? val1.CompareTo(val2) : val2.CompareTo(val1);
                    }

                    // Otherwise sort as strings
                    var cmp = string.Compare(text1, text2, StringComparison.Ordinal);
                    return _order == SortOrder.Ascending ? cmp : -cmp;
                }
                return 0;
            }
        }
    }
}
