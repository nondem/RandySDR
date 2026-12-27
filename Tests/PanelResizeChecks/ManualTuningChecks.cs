using System.Reflection;
using RandySDR;

internal static class ManualTuningChecks
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static void Run()
    {
        CheckTapeGestures();
        CheckTapeLabels();
        CheckSpectrumCoordinates();
        CheckFormTuning();
        Console.WriteLine("Manual tuning checks passed.");
    }

    private static void CheckTapeGestures()
    {
        using var tape = new FrequencyTapeControl { FrequencyHz = 100_000_000 };
        int changes = 0;
        tape.ValueChanged += (_, _) => changes++;
        SelectStep(tape, "100 Hz");
        Check(tape.StepHz == 100, "The 100 Hz pill must select the 100 Hz step.");
        Wheel(tape, 120, Keys.None);
        Check(tape.FrequencyHz == 100_000_100 && changes == 1, "A wheel notch must tune once.");
        Wheel(tape, 120, Keys.Shift);
        Check(tape.FrequencyHz == 100_000_110, "Shift must tune at one tenth of the selected step.");
        Wheel(tape, -120, Keys.Control);
        Check(tape.FrequencyHz == 99_999_110, "Ctrl must tune at ten times the selected step.");
        Wheel(tape, 120, Keys.Control | Keys.Shift);
        Check(tape.FrequencyHz == 99_999_210, "Ctrl and Shift together must cancel their multipliers.");
        Wheel(tape, -120, Keys.None);
        Wheel(tape, 60, Keys.None);
        Check(tape.FrequencyHz == 99_999_110, "Partial wheel input must accumulate.");
        Wheel(tape, 60, Keys.None);
        Check(tape.FrequencyHz == 99_999_210, "Two partial wheel deltas must make one step.");
        SelectStep(tape, "1 kHz");
        Check(tape.StepHz == 1000, "The 1 kHz pill must select the 1 kHz step.");
        Mouse(tape, "OnMouseDown", MouseButtons.Left, 100, 60);
        Mouse(tape, "OnMouseMove", MouseButtons.Left, 112, 60);
        Check(tape.FrequencyHz == 99_998_210, "Dragging right must scroll to lower frequencies.");
        Mouse(tape, "OnMouseUp", MouseButtons.Left, 112, 60);
        Mouse(tape, "OnMouseMove", MouseButtons.None, 124, 60);
        Check(tape.FrequencyHz == 99_998_210, "Released dragging must not tune.");
        tape.FrequencyHz = tape.MinimumHz;
        Wheel(tape, -120, Keys.None);
        Check(tape.FrequencyHz == tape.MinimumHz, "Input must clamp at the lower frequency limit.");
        tape.FrequencyHz = tape.MaximumHz;
        Wheel(tape, 120, Keys.None);
        Check(tape.FrequencyHz == tape.MaximumHz, "Input must clamp at the upper frequency limit.");
        tape.Enabled = false;
        Wheel(tape, -120, Keys.None);
        Check(tape.FrequencyHz == tape.MaximumHz, "Disabled tape must not tune.");
        using var eventTape = new FrequencyTapeControl { FrequencyHz = 100_000_000, StepHz = 1000 };
        var wheelEvent = new HandledMouseEventArgs(MouseButtons.None, 0, 0, 0, 60);
        Call(eventTape, "OnMouseWheel", wheelEvent);
        Check(wheelEvent.Handled && eventTape.FrequencyHz == 100_000_000,
            "The WinForms wheel handler must consume and accumulate a partial delta.");
        Wheel(eventTape, 60, Keys.None);
        Check(eventTape.FrequencyHz == 100_001_000,
            "The WinForms handler and deterministic wheel path must share their remainder.");
        using var image = new Bitmap(tape.Width, tape.Height);
        tape.DrawToBitmap(image, tape.ClientRectangle);
    }

    private static void CheckTapeLabels()
    {
        using var tape = new FrequencyTapeControl();
        var row = tape.Controls.OfType<FlowLayoutPanel>().Single();
        var expected = new (string Text, long Hz)[]
        {
            ("1 MHz", 1_000_000), ("100 kHz", 100_000), ("25 kHz", 25_000),
            ("12.5 kHz", 12_500), ("5 kHz", 5000), ("1 kHz", 1000), ("100 Hz", 100)
        };
        foreach (var step in expected)
        {
            SelectStep(tape, step.Text);
            Check(tape.StepHz == step.Hz && row.Controls.OfType<RadioButton>().Count(b => b.Checked) == 1,
                "Each step pill must select and highlight exactly one step.");
            Check(row.Controls.OfType<RadioButton>().Single(b => b.Text == step.Text).Cursor == Cursors.Hand,
                "Step pills must have a clickable cursor.");
        }
        foreach (float fontSize in new[] { 9f, 14f })
        {
            using var font = new Font("Segoe UI", fontSize);
            tape.Font = font;
            foreach (int width in new[] { 400, 600, 1000, 1600 })
            foreach (var step in expected)
            foreach (long frequency in new[] { 1L, 103_123_456L, (long)uint.MaxValue })
            {
                tape.Width = width;
                tape.StepHz = step.Hz;
                tape.FrequencyHz = frequency;
                tape.PerformLayout();
                var track = (Rectangle)Call(tape, "TrackBounds")!;
                int interval = (int)Call(tape, "MajorTickInterval", track)!;
                Check(new[] { 1, 2, 5, 10 }.Contains(interval), "Major ticks must use a clean step multiplier.");
                var labels = (List<(string Text, Rectangle Bounds)>)Call(tape, "TickLabels", track, interval)!;
                Check(labels.Count > 0, "The tape must show readable frequency tick labels.");
                for (int i = 0; i < labels.Count; i++)
                {
                    Size measured = TextRenderer.MeasureText(labels[i].Text, tape.Font, Size.Empty,
                        TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
                    Check(labels[i].Bounds.Width >= measured.Width && track.Contains(labels[i].Bounds),
                        "Each frequency label must fit its measured width and the track.");
                    if (i > 0)
                        Check(labels[i].Bounds.Left - labels[i - 1].Bounds.Right >= 28,
                            "Tick labels must have at least 28px of clear separation.");
                }
            }
            using var image = new Bitmap(tape.Width, tape.Height);
            tape.DrawToBitmap(image, tape.ClientRectangle);
        }
        var bounds = (Rectangle)Call(tape, "TrackBounds")!;
        Mouse(tape, "OnMouseMove", MouseButtons.None, bounds.Width / 2, bounds.Top + 5);
        Check(tape.Cursor == Cursors.SizeWE, "Hovering the track must advertise horizontal dragging.");
    }

    private static void CheckSpectrumCoordinates()
    {
        using var spectrum = new SpectrumDisplay { Size = new Size(1052, 300), Zoom = 4 };
        var data = Enumerable.Repeat(-80f, 4096).ToArray();
        spectrum.SetSpectrum(data, 100_000_000, 2_400_000, 12_500);
        Check(spectrum.TryGetFrequencyAt(new Point(544, 50), out long center) && center == 100_000_000,
            "The plot center must map to its acquisition center.");
        Check(spectrum.TryGetFrequencyAt(new Point(294, 50), out long quarter) && quarter == 99_850_000,
            "Click mapping must respect zoom and the plot margins.");
        Check(!spectrum.TryGetFrequencyAt(new Point(20, 50), out _) &&
            !spectrum.TryGetFrequencyAt(new Point(544, 299), out _), "Axes and margins must not tune.");
        FrequencyTuneEventArgs? request = null;
        spectrum.FrequencyTuneRequested += (_, e) => request = e;
        Click(spectrum, new Point(294, 50), MouseButtons.Left, Keys.None);
        Check(request is { Exact: false, FrequencyHz: 99_850_000 }, "Plain left-click must request snap tuning.");
        Click(spectrum, new Point(294, 50), MouseButtons.Left, Keys.Shift);
        Check(request is { Exact: true }, "Shift-click must bypass snap.");
        Click(spectrum, new Point(294, 50), MouseButtons.Right, Keys.None);
        Check(request is { Exact: true }, "Right-click must bypass snap.");
        spectrum.SetTunedFrequency(99_850_000, preserveView: true);
        spectrum.SetSpectrum(data, 99_850_000, 2_400_000, 12_500);
        Check(spectrum.ViewCenterHz == 100_000_000 &&
            spectrum.TryGetFrequencyAt(new Point(544, 50), out center) && center == 100_000_000,
            "Retuning must not shift a held viewport when a fresh frame arrives.");
        using (var heldImage = new Bitmap(spectrum.Width, spectrum.Height))
            spectrum.DrawToBitmap(heldImage, spectrum.ClientRectangle);
        spectrum.SetTunedFrequency(99_850_000);
        Check(spectrum.ViewCenterHz == 99_850_000, "Normal manual tuning must center its new frequency.");
        using var image = new Bitmap(spectrum.Width, spectrum.Height);
        spectrum.DrawToBitmap(image, spectrum.ClientRectangle);
    }

    private static void CheckFormTuning()
    {
        string directory = Path.Combine(Path.GetTempPath(), "RandySDR-manual-tuning-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var ctor = typeof(Form1).GetConstructor(Private, null, new[] { typeof(string) }, null)!;
            using var form = (Form1)ctor.Invoke(new object[] { directory });
            form.ShowInTaskbar = false;
            form.Show();
            Call(form, "UpdateControlsState", true);
            Call(form, "SwitchMode", OperatingMode.Manual);
            Application.DoEvents();
            var selector = Field<FrequencySelector>(form, "numFrequency");
            var tape = Field<FrequencyTapeControl>(form, "_frequencyTape");
            var spectrum = Field<SpectrumDisplay>(form, "picSpectrum");
            int changes = 0;
            selector.ValueChanged += (_, _) => changes++;
            tape.FrequencyHz = 103_101_000;
            Check(selector.Value == 103.101m && changes == 1, "Tape changes must retune the selector exactly once.");
            selector.Value = 103.1m;
            Check(tape.FrequencyHz == 103_100_000 && changes == 2, "Selector changes must synchronize without feedback.");
            Wheel(tape, 120, Keys.Control);
            Check(tape.FrequencyHz == 103_110_000 && selector.Value == 103.11m && changes == 3,
                "A modified tape wheel step must synchronize the selector exactly once.");
            var digit = Field<TextBox[]>(selector, "digitBoxes")[9];
            var digitPoint = new Point(digit.Left + digit.Width / 2, digit.Top + digit.Height / 2);
            Check((bool)Call(selector, "ApplyWheel", digitPoint, 120)! &&
                selector.Value == 103.110001m && tape.FrequencyHz == 103_110_001 && changes == 4,
                "A selector wheel step must synchronize the tape exactly once.");
            selector.Value = 103.1m;
            Check((long)Call(form, "SnapManualFrequency", 103_173_000L)! == 103_100_000,
                "FM broadcast must snap relative to its 88.1 MHz raster origin.");
            Check((long)Call(form, "SnapManualFrequency", 27_555_888L)! == 27_555_000,
                "CB tuning must use the nearest channel.");
            var data = Enumerable.Repeat(-80f, 4096).ToArray();
            spectrum.SetSpectrum(data, 103_100_000, 2_400_000, 200_000);
            Point point = new(44 + (spectrum.Width - 52) * 57 / 100, 50);
            Check(spectrum.TryGetFrequencyAt(point, out long exactHz), "The test click must map to a valid FFT bin.");
            Click(spectrum, point, MouseButtons.Left, Keys.None);
            Check(selector.Value == 103.3m && spectrum.ViewCenterHz == 103_100_000,
                "Auto-Step click must snap without recentering.");
            spectrum.SetSpectrum(data, 103_300_000, 2_400_000, 200_000);
            Click(spectrum, point, MouseButtons.Right, Keys.None);
            Check(selector.Value != 103.3m && spectrum.ViewCenterHz == 103_100_000,
                "Right-click must bypass the band raster and retain the viewport.");
            spectrum.SetSpectrum(data, 103_100_000, 2_400_000, 200_000);
            Click(spectrum, point, MouseButtons.Left, Keys.Shift);
            Check(selector.Value == exactHz / 1_000_000m, "Shift-click must tune the exact mapped bin.");
            Field<CheckBox>(form, "_autoStep").Checked = false;
            Click(spectrum, point, MouseButtons.Left, Keys.None);
            Check(selector.Value == exactHz / 1_000_000m, "Disabling Auto-Step must bypass snap.");
            Field<CheckBox>(form, "_centerOnClick").Checked = true;
            Click(spectrum, point, MouseButtons.Left, Keys.None);
            Check(spectrum.CenterOnClick && spectrum.ViewCenterHz == (double)selector.Value * 1e6,
                "The Manual toggle must enable click recentering.");
            Field<CheckedPresetList>(form, "_lstPresets").SetCheckedIndices(Array.Empty<int>());
            var settings = Field<ScanSettings>(form, "_scanSettings");
            settings.StartMHz = 100;
            settings.StopMHz = 110;
            settings.StepKHz = 12.5;
            Check((long)Call(form, "SnapManualFrequency", 103_173_000L)! == 103_175_000,
                "A custom active range must take precedence over a recognized band's raster.");
            Call(form, "SwitchMode", OperatingMode.Scan);
            decimal before = selector.Value;
            Click(spectrum, point, MouseButtons.Right, Keys.None);
            Check(selector.Value == before, "Spectrum clicks in Scan mode must not interfere with the scanner.");
            Call(form, "UpdateControlsState", false);
            Check(!tape.Enabled && !selector.Enabled, "Closing the device must disable both manual tuning controls.");
        }
        finally { Directory.Delete(directory, true); }
    }

    private static void Wheel(FrequencyTapeControl tape, int delta, Keys keys) => Call(tape, "ApplyWheel", delta, keys);
    private static void SelectStep(FrequencyTapeControl tape, string text) =>
        Call(tape.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<RadioButton>().Single(b => b.Text == text),
            "OnClick", EventArgs.Empty);
    private static void Click(SpectrumDisplay spectrum, Point point, MouseButtons button, Keys keys) =>
        Call(spectrum, "RequestTune", point, button, keys);
    private static void Mouse(Control control, string method, MouseButtons button, int x, int y) =>
        Call(control, method, new MouseEventArgs(button, 1, x, y, 0));
    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, Private)!.GetValue(instance)!;
    private static object? Call(object instance, string method, params object[] args) =>
        instance.GetType().GetMethod(method, Private)!.Invoke(instance, args);
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
