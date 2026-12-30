// Form1 - visual polish: deep window background, flat accent buttons, bolder status bar.
// Cards themselves are drawn by CardGroupBox.
namespace RandySDR
{
    public partial class Form1
    {
        private static readonly Color WindowColor = Color.FromArgb(18, 20, 27);
        private static readonly Color ButtonColor = Color.FromArgb(44, 52, 70);

        private void ApplyVisualPolish()
        {
            BackColor = WindowColor;
            _workspaceScroll.BackColor = WindowColor;
            _workspace.BackColor = WindowColor;
            StyleButtons(this);
            ImproveDisabledContrast(this);
            foreach (var mode in new[] { _scanModeButton, _manualModeButton })
            {
                mode.FlatStyle = FlatStyle.Flat;
                mode.BackColor = ButtonColor;
                mode.ForeColor = Color.FromArgb(235, 238, 245);
                mode.TextAlign = ContentAlignment.MiddleCenter;
                mode.MinimumSize = new Size(88 * DeviceDpi / 96, 0);
                mode.FlatAppearance.BorderColor = CardGroupBox.BorderColor;
                mode.FlatAppearance.CheckedBackColor = Color.FromArgb(0, 110, 170);
            }

            btnStart.BackColor = Color.FromArgb(30, 120, 70);
            btnStop.BackColor = Color.FromArgb(150, 50, 50);
            _btnScanToggle.BackColor = Color.FromArgb(0, 110, 170);
            _btnRobotScan.BackColor = Color.FromArgb(0, 110, 170);

            lblStatus.BackColor = Color.FromArgb(26, 30, 40);
            lblStatus.ForeColor = Color.FromArgb(150, 220, 255);
            lblStatus.Padding = new Padding(10, 0, 0, 0);
        }

        private static readonly Color DisabledTextColor = Color.FromArgb(128, 136, 154);

        // The system draws disabled captions almost black, which disappears on the dark cards.
        private static void ImproveDisabledContrast(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                if (c is Button or CheckBox or RadioButton or Label) c.Paint += PaintDisabledText;
                ImproveDisabledContrast(c);
            }
        }

        private static void PaintDisabledText(object? sender, PaintEventArgs e)
        {
            var c = (Control)sender!;
            if (c.Enabled) return;
            var area = c.ClientRectangle;
            var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
            if (c is Button)
            {
                area.Inflate(-2, -2);
                flags |= TextFormatFlags.HorizontalCenter;
            }
            else if (c is CheckBox or RadioButton)
            {
                int glyph = 15 * c.DeviceDpi / 96;
                area = new Rectangle(glyph, 0, area.Width - glyph, area.Height);
                flags |= TextFormatFlags.LeftAndRightPadding;
            }
            else
                flags = TextFormatFlags.WordBreak | (c is Label { TextAlign: ContentAlignment.MiddleLeft }
                    ? TextFormatFlags.VerticalCenter : TextFormatFlags.Top);
            using (var back = new SolidBrush(c.BackColor)) e.Graphics.FillRectangle(back, area);
            // Coloured primary buttons need a lighter caption to stay readable while disabled.
            var color = c is Button && c.BackColor != ButtonColor ? Color.FromArgb(188, 202, 218) : DisabledTextColor;
            TextRenderer.DrawText(e.Graphics, c.Text, c.Font, area, color, flags);
        }

        private static void StyleButtons(Control parent)
        {
            foreach (Control c in parent.Controls)
            {
                if (c is Button b)
                {
                    b.FlatStyle = FlatStyle.Flat;
                    b.UseVisualStyleBackColor = false;
                    b.BackColor = ButtonColor;
                    b.ForeColor = Color.FromArgb(235, 238, 245);
                    b.FlatAppearance.BorderColor = CardGroupBox.BorderColor;
                    b.FlatAppearance.MouseOverBackColor = Color.FromArgb(60, 72, 96);
                    b.FlatAppearance.MouseDownBackColor = CardGroupBox.AccentColor;
                    b.Cursor = Cursors.Hand;
                }
                StyleButtons(c);
            }
        }
    }
}
