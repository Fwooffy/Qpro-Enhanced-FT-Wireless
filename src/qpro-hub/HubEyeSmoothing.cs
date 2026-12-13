namespace QproFaceTracking.Hub;

internal sealed partial class HubForm
{
    private readonly DarkSlider _eyeSmoothing = new()
    {
        Minimum = 0, Maximum = 100, Value = 0, SmallChange = 1,
        Width = 96, Height = 28,
        BackColor = Panel, AccessibleName = "Direct eye smoothing",
        AccessibleDescription = "Zero is off. Higher smoothing steadies eye direction with slower response."
    };
    private readonly Label _eyeSmoothingValue = new() { AutoSize = true, Anchor = AnchorStyles.Right, ForeColor = TextBody };

    private void ConfigureEyeSmoothing()
    {
        _eyeSmoothing.Value = _previewOnly ? 0 : HubEyeSmoothingPreference.Load();
        RefreshEyeSmoothingText();
        bool pendingSave = false;
        _eyeSmoothing.ValueChanged += (_, _) =>
        {
            RefreshEyeSmoothingText();
            UpdateDirectEyeSmoothing();
            if (_eyeSmoothing.Capture) pendingSave = true;
            else Save();
        };
        _eyeSmoothing.MouseCaptureChanged += (_, _) =>
        {
            if (!_eyeSmoothing.Capture && pendingSave) Save();
        };

        void Save()
        {
            pendingSave = false;
            if (_previewOnly) return;
            try { HubEyeSmoothingPreference.Save(_eyeSmoothing.Value); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { AppendLog("Could not save direct eye smoothing: " + error.Message); }
        }
    }

    private void RefreshEyeSmoothingText() => _eyeSmoothingValue.Text =
        _eyeSmoothing.Value == 0 ? "Off (0%)" : $"{_eyeSmoothing.Value}%";

    private void UpdateDirectEyeSmoothing()
    {
        _directSession?.UpdateEyeSmoothing(_eyeSmoothing.Value);
        _nativeIdleSession?.UpdateEyeSmoothing(_eyeSmoothing.Value);
    }

    private Control BuildEyeSmoothingControl()
    {
        var panel = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, BackColor = Panel
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var rowHeight = Math.Max(LogicalToDeviceUnits(32), Font.Height + LogicalToDeviceUnits(10));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, rowHeight));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var controls = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Fill, Height = rowHeight,
            ColumnCount = 3, RowCount = 1, MaximumSize = new Size(620, 0), Margin = Padding.Empty
        };
        controls.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        controls.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        controls.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        controls.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var title = SectionTitle("Eye smoothing", HubIcon.Eyes);
        title.Anchor = AnchorStyles.Left;
        title.Margin = new Padding(0, 0, 12, 0);
        controls.Controls.Add(title, 0, 0);
        _eyeSmoothing.Dock = DockStyle.Fill;
        _eyeSmoothing.Margin = new Padding(0, 3, 8, 0);
        controls.Controls.Add(_eyeSmoothing, 1, 0);
        _eyeSmoothingValue.AccessibleName = "Eye smoothing amount";
        _eyeSmoothingValue.MinimumSize = new Size(64, 0);
        _eyeSmoothingValue.TextAlign = ContentAlignment.MiddleRight;
        controls.Controls.Add(_eyeSmoothingValue, 2, 0);
        panel.Controls.Add(controls, 0, 0);
        var help = Info("Increase smoothing to reduce jitter. Set it to 0% for the fastest response.");
        help.Margin = new Padding(0, 6, 0, 0);
        panel.Controls.Add(help, 0, 1);
        return panel;
    }
}
