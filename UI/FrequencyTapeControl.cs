using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace RandySDR
{
    public class FrequencyTapeControl : UserControl, IMessageFilter
    {
        private long _frequencyHz = 103_100_000;
        private long _stepHz = 1000;
        private long _minimumHz = 1, _maximumHz = uint.MaxValue;
        private Point? _dragStart;
        private long _dragFrequency;
        private int _wheelRemainder;
        private readonly FrequencySelector? _selector;
        private readonly FlowLayoutPanel _stepRow;
        private readonly Dictionary<RadioButton, long> _stepButtons = new();
        private bool _updatingSteps;
        private static readonly (long Hz, string Text)[] Steps =
        {
            (1_000_000, "1 MHz"), (100_000, "100 kHz"), (25_000, "25 kHz"),
            (12_500, "12.5 kHz"), (5000, "5 kHz"), (1000, "1 kHz"), (100, "100 Hz")
        };
        private const TextFormatFlags LabelFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
        private const int TickSpacing = 12;

        public event EventHandler? ValueChanged;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public long FrequencyHz
        {
            get => _frequencyHz;
            set
            {
                if (value < MinimumHz || value > MaximumHz) throw new ArgumentOutOfRangeException(nameof(value));
                if (_frequencyHz == value) return;
                _frequencyHz = value;
                Invalidate();
                ValueChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public long StepHz
        {
            get => _stepHz;
            set
            {
                if (value <= 0 || value > uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(value));
                _stepHz = value;
                _wheelRemainder = 0;
                _dragStart = null;
                Capture = false;
                UpdateStepButtons();
                Invalidate();
            }
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public long MinimumHz
        {
            get => _minimumHz;
            set
            {
                if (value < 0 || value > _maximumHz) throw new ArgumentOutOfRangeException(nameof(value));
                _minimumHz = value;
                FrequencyHz = Math.Clamp(_frequencyHz, _minimumHz, _maximumHz);
            }
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public long MaximumHz
        {
            get => _maximumHz;
            set
            {
                if (value < _minimumHz || value > uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(value));
                _maximumHz = value;
                FrequencyHz = Math.Clamp(_frequencyHz, _minimumHz, _maximumHz);
            }
        }

        public FrequencyTapeControl()
        {
            Name = "frequencyTape";
            AccessibleName = "Manual frequency tuning tape";
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Color.FromArgb(15, 19, 27);
            ForeColor = CardGroupBox.ActiveTextColor;
            MinimumSize = new Size(400, 130);
            Size = new Size(600, 130);
            TabStop = true;
            _stepRow = new FlowLayoutPanel
            {
                Name = "tapeSteps", Dock = DockStyle.Top, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
                Margin = Padding.Empty, Padding = new Padding(4, 3, 4, 3)
            };
            foreach (var step in Steps)
            {
                var button = new RadioButton
                {
                    Text = step.Text, AccessibleName = $"Tune in {step.Text} steps",
                    Appearance = Appearance.Button, AutoSize = true, FlatStyle = FlatStyle.Flat,
                    UseVisualStyleBackColor = false, Cursor = Cursors.Hand,
                    Padding = new Padding(5, 2, 5, 2), Margin = new Padding(2),
                    TextAlign = ContentAlignment.MiddleCenter
                };
                _stepButtons.Add(button, step.Hz);
                button.CheckedChanged += (_, _) =>
                {
                    if (!_updatingSteps && button.Checked) StepHz = _stepButtons[button];
                };
                _stepRow.Controls.Add(button);
            }
            Controls.Add(_stepRow);
            UpdateStepButtons();
            UpdateMinimumSize();
        }

        internal FrequencyTapeControl(FrequencySelector selector) : this()
        {
            _selector = selector;
            selector.Dock = DockStyle.Bottom;
            Controls.Add(selector);
            UpdateMinimumSize();
            Height = MinimumSize.Height;
        }

        private void UpdateStepButtons()
        {
            _updatingSteps = true;
            try
            {
                foreach (var (button, hz) in _stepButtons)
                {
                    bool active = hz == StepHz;
                    button.Checked = active;
                    button.BackColor = active ? Color.FromArgb(28, 83, 108) : Color.FromArgb(23, 29, 39);
                    button.ForeColor = active ? Color.White : ForeColor;
                    button.FlatAppearance.BorderColor = active ? CardGroupBox.AccentColor : CardGroupBox.BorderColor;
                    button.FlatAppearance.CheckedBackColor = Color.FromArgb(28, 83, 108);
                    button.FlatAppearance.MouseOverBackColor = Color.FromArgb(38, 65, 82);
                }
            }
            finally { _updatingSteps = false; }
        }

        private void UpdateMinimumSize()
        {
            if (_stepRow == null) return;
            Size row = _stepRow.GetPreferredSize(Size.Empty);
            MinimumSize = new Size(Math.Max(Math.Max(400, row.Width), _selector?.MinimumSize.Width ?? 0),
                Math.Max(130, row.Height + Font.Height * 2 + 50) + (_selector?.Height ?? 0));
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            UpdateMinimumSize();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Application.AddMessageFilter(this);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            Application.RemoveMessageFilter(this);
            base.OnHandleDestroyed(e);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(Point point);

        bool IMessageFilter.PreFilterMessage(ref Message message)
        {
            if (message.Msg != 0x020A || !Enabled || !Visible) return false;
            if (Control.FromChildHandle(WindowFromPoint(Cursor.Position)) != this)
            {
                _wheelRemainder = 0;
                return false;
            }
            long flags = (long)message.WParam;
            Keys modifiers = ((flags & 4) != 0 ? Keys.Shift : Keys.None)
                | ((flags & 8) != 0 ? Keys.Control : Keys.None);
            ApplyWheel((short)((flags >> 16) & 0xffff), modifiers);
            return true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            Rectangle track = TrackBounds();
            if (track.Height <= 0 || track.Width <= 0) return;
            string stepText = Steps.FirstOrDefault(step => step.Hz == StepHz).Text
                ?? $"{StepHz:N0} Hz";
            TextRenderer.DrawText(g, $"Drag / Wheel - Step: {stepText}", Font,
                new Point(track.Left + 8, track.Top + 2), Color.FromArgb(140, 165, 182), LabelFlags);
            int tickTop = track.Top + Font.Height + 12;
            int center = Width / 2;
            int majorInterval = MajorTickInterval(track);
            using var minorPen = new Pen(Color.FromArgb(78, 109, 128));
            using var majorPen = new Pen(CardGroupBox.AccentColor);
            foreach (var tick in VisibleTicks(track))
            {
                bool major = tick.Index % majorInterval == 0;
                g.DrawLine(major ? majorPen : minorPen, tick.X, tickTop, tick.X, tickTop + (major ? 20 : 10));
            }
            foreach (var label in TickLabels(track, majorInterval))
                TextRenderer.DrawText(g, label.Text, Font, label.Bounds, ForeColor, LabelFlags);

            int fadeWidth = Math.Min(24, track.Width / 4);
            if (fadeWidth > 0 && track.Bottom > tickTop)
            {
                using var leftFade = new LinearGradientBrush(
                    new Rectangle(track.Left, tickTop, fadeWidth, track.Bottom - tickTop),
                    BackColor, Color.FromArgb(0, BackColor), LinearGradientMode.Horizontal);
                using var rightFade = new LinearGradientBrush(
                    new Rectangle(track.Right - fadeWidth, tickTop, fadeWidth, track.Bottom - tickTop),
                    Color.FromArgb(0, BackColor), BackColor, LinearGradientMode.Horizontal);
                g.FillRectangle(leftFade, track.Left, tickTop, fadeWidth, track.Bottom - tickTop);
                g.FillRectangle(rightFade, track.Right - fadeWidth, tickTop, fadeWidth, track.Bottom - tickTop);
            }
            g.SmoothingMode = SmoothingMode.None;
            using var marker = new Pen(CardGroupBox.AccentColor);
            using var needle = new SolidBrush(CardGroupBox.AccentColor);
            g.DrawLine(marker, center, tickTop + 5, center, track.Bottom - 4);
            g.FillPolygon(needle, new[]
            {
                new Point(center - 5, tickTop - 4), new Point(center + 5, tickTop - 4),
                new Point(center, tickTop + 4)
            });
        }

        private Rectangle TrackBounds() => Rectangle.FromLTRB(0, _stepRow.Bottom + 2,
            Width, Height - (_selector?.Height ?? 0) - 4);

        private IEnumerable<(long Index, long Hz, int X)> VisibleTicks(Rectangle track)
        {
            long first = FrequencyHz / StepHz - track.Width / TickSpacing / 2 - 2;
            long last = FrequencyHz / StepHz + track.Width / TickSpacing / 2 + 2;
            for (long index = first; index <= last; index++)
            {
                long hz = index * StepHz;
                if (hz < MinimumHz || hz > MaximumHz) continue;
                int x = Width / 2 + (int)Math.Round((hz - FrequencyHz) / (double)StepHz * TickSpacing);
                if (x >= track.Left && x < track.Right) yield return (index, hz, x);
            }
        }

        private int MajorTickInterval(Rectangle track)
        {
            int width = VisibleTicks(track).Select(tick => MeasureLabel(TickText(tick.Hz)).Width).DefaultIfEmpty(0).Max();
            foreach (int interval in new[] { 1, 2, 5, 10 })
                if (interval * TickSpacing >= width + 28) return interval;
            return 10;
        }

        private static string TickText(long hz) => $"{hz / 1e6:0.######}";
        private Size MeasureLabel(string text) => TextRenderer.MeasureText(text, Font, Size.Empty, LabelFlags);

        private List<(string Text, Rectangle Bounds)> TickLabels(Rectangle track, int majorInterval)
        {
            var labels = new List<(string Text, Rectangle Bounds)>();
            int lastRight = track.Left - 28;
            foreach (var tick in VisibleTicks(track))
            {
                if (tick.Index % majorInterval != 0) continue;
                string text = TickText(tick.Hz);
                Size size = MeasureLabel(text);
                var bounds = new Rectangle(tick.X - size.Width / 2, track.Top + Font.Height + 36, size.Width, size.Height);
                if (bounds.Left < track.Left + 8 || bounds.Right > track.Right - 8 ||
                    bounds.Left < lastRight + 28 || bounds.Bottom > track.Bottom) continue;
                labels.Add((text, bounds));
                lastRight = bounds.Right;
            }
            return labels;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (!Enabled || e.Button != MouseButtons.Left) return;
            Focus();
            if (!TrackBounds().Contains(e.Location)) return;
            _dragStart = e.Location;
            _dragFrequency = FrequencyHz;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (Enabled && _dragStart is Point start)
                Tune(_dragFrequency + (decimal)(start.X - e.X) / TickSpacing * ModifiedStep(ModifierKeys));
            Cursor = TrackBounds().Contains(e.Location) ? Cursors.SizeWE : Cursors.Default;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            _dragStart = null;
            Capture = false;
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) _dragStart = null;
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            _wheelRemainder = 0;
            _dragStart = null;
            Capture = false;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            ApplyWheel(e.Delta, ModifierKeys);
            if (e is HandledMouseEventArgs handled) handled.Handled = true;
        }

        private decimal ModifiedStep(Keys modifiers) => StepHz
            * (modifiers.HasFlag(Keys.Control) ? 10m : 1m)
            / (modifiers.HasFlag(Keys.Shift) ? 10m : 1m);

        internal void ApplyWheel(int delta, Keys modifiers)
        {
            if (!Enabled) return;
            _wheelRemainder += delta;
            int notches = _wheelRemainder / 120;
            _wheelRemainder %= 120;
            Tune(FrequencyHz + notches * ModifiedStep(modifiers));
        }

        private void Tune(decimal hz) => FrequencyHz = (long)Math.Clamp(
            decimal.Round(hz, 0, MidpointRounding.AwayFromZero), MinimumHz, MaximumHz);
    }
}
