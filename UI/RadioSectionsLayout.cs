namespace RandySDR
{
    internal sealed class RadioSectionsLayout : TableLayoutPanel
    {
        private bool _measuring;

        public override Size GetPreferredSize(Size proposedSize)
        {
            UpdateRowHeights(proposedSize.Width > 0 ? proposedSize.Width : Width);
            return base.GetPreferredSize(proposedSize);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            UpdateRowHeights(ClientSize.Width);
            base.OnLayout(e);
        }

        private void UpdateRowHeights(int width)
        {
            if (_measuring || width <= 0 || RowStyles.Count < RowCount) return;
            _measuring = true;
            SuspendLayout();
            try
            {
                // Measure each section at its actual column width; nested auto-sized tables
                // otherwise estimate wrapped rows using an unconstrained width.
                var heights = new int[RowCount];
                foreach (Control section in Controls)
                {
                    if (section.Controls.Count != 2) continue;
                    int row = GetRow(section);
                    if (row < 0 || row >= RowCount) continue;
                    int column = GetColumn(section);
                    if (column < 0) continue;
                    int columnWidth = GetColumnSpan(section) == ColumnCount ? width
                        : (int)(width * ColumnStyles[column].Width / 100);
                    int innerWidth = Math.Max(1, columnWidth - section.Margin.Horizontal - section.Padding.Horizontal);
                    Control heading = section.Controls[0];
                    Control content = section.Controls[1];
                    int height = section.Margin.Vertical + section.Padding.Vertical
                        + heading.GetPreferredSize(new Size(innerWidth, 0)).Height + heading.Margin.Vertical
                        + content.GetPreferredSize(new Size(innerWidth, 0)).Height + content.Margin.Vertical;
                    heights[row] = Math.Max(heights[row], height);
                }
                for (int row = 0; row < RowCount; row++)
                    if (RowStyles[row].Height != heights[row])
                        RowStyles[row].Height = heights[row];
            }
            finally
            {
                ResumeLayout(false);
                _measuring = false;
            }
        }
    }
}
