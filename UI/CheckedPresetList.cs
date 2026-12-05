namespace RandySDR
{
    public sealed class CheckedPresetList : CheckedListBox
    {
        private bool _updating;
        public event EventHandler? CheckedPresetsChanged;

        public CheckedPresetList()
        {
            CheckOnClick = true;
            IntegralHeight = false;
            ItemCheck += PresetItemCheck;
            FontChanged += (_, _) => FitItems();
        }

        public IReadOnlyList<int> CheckedPresetIndices => Enumerable.Range(1, Math.Max(0, Items.Count - 1))
            .Where(GetItemChecked).ToArray();

        public int PresetIndex => CheckedPresetIndices.FirstOrDefault();

        public void FitItems() => Height = ItemHeight * Items.Count + SystemInformation.BorderSize.Height * 2 + 2;

        public void SetCheckedIndices(IEnumerable<int> indices)
        {
            var selected = indices.Where(i => i > 0 && i < Items.Count).Distinct().ToArray();
            _updating = true;
            for (int i = 0; i < Items.Count; i++)
                SetItemChecked(i, i == 0 ? selected.Length == 0 : selected.Contains(i));
            _updating = false;
            CheckedPresetsChanged?.Invoke(this, EventArgs.Empty);
        }

        private void PresetItemCheck(object? sender, ItemCheckEventArgs e)
        {
            if (_updating) return;
            var selected = CheckedPresetIndices.ToHashSet();
            if (e.Index == 0)
                selected.Clear();
            else if (e.NewValue == CheckState.Checked)
                selected.Add(e.Index);
            else
                selected.Remove(e.Index);
            // ItemCheck occurs before the control commits its new state.
            BeginInvoke(() => SetCheckedIndices(selected));
        }
    }
}
