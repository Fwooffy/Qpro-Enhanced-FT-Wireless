using System.Drawing.Drawing2D;

namespace QproFaceTracking.Hub;

// A fixed example makes small edits comparable. It has its own clock and history,
// so opening the editor never samples a camera or writes to the active session.
internal sealed class FilterResponsePreview : Control
{
    private sealed class PreviewClock : TimeProvider
    {
        public override long TimestampFrequency => 60;
        public long Frame { get; set; }
        public override long GetTimestamp() => Frame;
    }

    private static readonly float[] Input = Enumerable.Range(0, 121).Select(frame => frame switch
    {
        < 9 => 0f,
        < 21 => .12f * MathF.Sin((frame - 9) * MathF.PI / 12),
        < 28 => 0f,
        < 46 => .5f * (frame - 28) / 18,
        < 63 => .5f,
        < 72 => .5f + .5f * (frame - 63) / 9,
        < 86 => 1f,
        < 97 => (97 - frame) / 11f,
        _ => 0f
    }).ToArray();

    private float[]? _filtered;
    private string _caption = "";

    internal FilterResponsePreview()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        TabStop = false;
        BackColor = HubForm.Inset;
        AccessibleRole = AccessibleRole.Graphic;
        AccessibleName = "Example filter response";
        Dock = DockStyle.Top;
        Height = 248;
        Margin = Padding.Empty;
    }

    internal void ShowExample(VrchatTrackingFilterTarget target, VrchatTrackingFilterRule rule)
    {
        _filtered = Simulate(target, rule);
        _caption = _filtered == null ? "Check the input and output ranges." :
            rule.IsIdentity ? "Input and output match." :
            rule.Enabled ? "Example with these settings." : "Example if you enable this filter.";
        AccessibleDescription = _filtered == null ? _caption :
            $"{target.Label}. {_caption} At half strength, the example reaches {_filtered[62]:P0}.";
        Invalidate();
    }

    internal static float[]? Simulate(VrchatTrackingFilterTarget target, VrchatTrackingFilterRule rule)
    {
        if (rule.InputMinimum >= rule.InputMaximum || rule.Minimum > rule.Maximum)
            return null;

        var clock = new PreviewClock();
        var filters = new VrchatTrackingFilters(clock);
        var settings = VrchatTrackingFilterSettings.Empty.With(target.Id, rule with { Enabled = true });
        string channel = target.Channels[0];
        bool blink = channel is VrchatTrackingFilterTargets.LeftOpenness or VrchatTrackingFilterTargets.RightOpenness;
        bool pupil = channel is VrchatTrackingFilterTargets.LeftPupil or VrchatTrackingFilterTargets.RightPupil;
        var sample = new Dictionary<string, float>(1);
        var output = new float[Input.Length];
        for (int i = 0; i < Input.Length; i++)
        {
            clock.Frame = i;
            float strength = Input[i];
            sample[channel] = blink ? 1 - strength : pupil ? .5f + strength / 2 : strength;
            float value = filters.Apply(sample, settings)[channel];
            output[i] = blink ? 1 - value : pupil ? 2 * value - 1 : value;
        }
        return output;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        int Px(int n) => LogicalToDeviceUnits(n);
        int edge = Px(14);
        int line = Font.Height;
        var plot = Rectangle.FromLTRB(edge + Px(46), edge + line * 2 + Px(8),
            Width - edge - Px(4), Height - edge - 2 * line - Px(10));
        if (plot.Width < Px(80) || plot.Height < line * 2) return;

        void Label(string text, int x, int y, Color color) =>
            TextRenderer.DrawText(g, text, Font, new Rectangle(x, y, Width - x - edge, line + 2), color,
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        using var raw = new Pen(HubForm.Muted, Px(2)) { DashStyle = DashStyle.Dash };
        using var result = new Pen(HubForm.Accent, Px(2)) { LineJoin = LineJoin.Round };
        using var grid = new Pen(HubForm.RaisedHover);
        void Key(int x, Pen pen, string name)
        {
            g.DrawLine(pen, x, edge + line / 2, x + Px(22), edge + line / 2);
            Label(name, x + Px(29), edge, pen.Color);
        }
        Key(edge, raw, "Example input");
        Key(edge + Px(152), result, "Filtered");
        for (int i = 0; i <= 2; i++)
        {
            int y = plot.Bottom - i * plot.Height / 2;
            g.DrawLine(grid, plot.Left, y, plot.Right, y);
            Label($"{i * 50}%", edge, y - line / 2, HubForm.Muted);
        }
        Label("0 s", plot.Left, plot.Bottom + Px(4), HubForm.Muted);
        Label("1 s", plot.Left + plot.Width / 2 - Px(8), plot.Bottom + Px(4), HubForm.Muted);
        Label("2 s", plot.Right - Px(20), plot.Bottom + Px(4), HubForm.Muted);
        Label(_caption, edge, Height - edge - line, _filtered == null ? HubForm.Warning : HubForm.TextBody);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        void Trace(Pen pen, float[] values)
        {
            var points = new PointF[values.Length];
            for (int i = 0; i < values.Length; i++)
                points[i] = new PointF(plot.Left + plot.Width * (float)i / (values.Length - 1),
                    plot.Bottom - plot.Height * values[i]);
            g.DrawLines(pen, points);
        }
        Trace(raw, Input);
        if (_filtered != null) Trace(result, _filtered);
    }
}
