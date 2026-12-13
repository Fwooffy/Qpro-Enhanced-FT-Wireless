namespace QproFaceTracking.Hub;

internal sealed partial class HubForm
{
    private VrchatTrackingFilterSettings? _trackingFilters;
    private VrchatTrackingFilterSettings TrackingFilters => _trackingFilters ??=
        _previewOnly ? VrchatTrackingFilterSettings.Empty : HubTrackingFiltersPreference.Load();
    private event Action<string, bool>? TrackingFilterChanged;

    private void UpdateDirectTrackingFilters()
    {
        _directSession?.UpdateTrackingFilters(TrackingFilters);
        _nativeIdleSession?.UpdateTrackingFilters(TrackingFilters);
    }

    private bool SetTrackingFilter(string target, VrchatTrackingFilterRule rule, bool browShortcut = false)
    {
        var next = TrackingFilters.With(target, rule);
        if (!_previewOnly && !ReferenceEquals(next, TrackingFilters))
        {
            try { HubTrackingFiltersPreference.Save(next); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                AppendLog("Could not save tracking filter: " + error.Message);
                return false;
            }
        }
        _trackingFilters = next;
        UpdateDirectTrackingFilters();
        TrackingFilterChanged?.Invoke(target, browShortcut);
        return true;
    }

    private Control BuildCustomFiltersControl()
    {
        var workspace = Card();
        var preview = new FilterResponsePreview();
        var card = new BufferedTableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Top, Margin = Padding.Empty
        };
        card.ColumnCount = 1;
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        card.Controls.Add(SectionTitle("Custom expression filters", HubIcon.Sliders));
        card.Controls.Add(Info("Individual filters take priority over group settings."));

        var scope = new HubDropDown { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "Apply filter to" };
        scope.Items.AddRange(["Expression group", "Individual expression"]);
        var target = new HubDropDown { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "Filter target" };
        ConfigureDropDown(scope);
        ConfigureDropDown(target);
        var targetHelp = Info("");
        targetHelp.Margin = new Padding(0, 0, 0, 6);
        var enabled = FeatureToggle("Enable this filter", false);
        enabled.MaximumSize = new Size(520, 0);
        var inputMinimum = FilterNumber("Input minimum (%)", 100, step: 1);
        var inputMaximum = FilterNumber("Input maximum (%)", 100, step: 1);
        inputMinimum.AccessibleDescription = "This sets the point where the input starts to produce a response.";
        inputMaximum.AccessibleDescription = "This sets the input needed to reach full strength before gain and output limits.";
        var gain = FilterNumber("Response strength (%)", VrchatTrackingFilterRule.MaximumGain, step: 5);
        gain.AccessibleDescription = "100% keeps the strength after the input range and movement threshold.";
        var deadzone = FilterNumber("Ignore small movements (%)", 100, step: 1);
        deadzone.AccessibleDescription = "Higher settings suppress more small motions after applying the input range.";
        var minimum = FilterNumber("Output minimum (%)", 100, step: 1);
        var maximum = FilterNumber("Output maximum (%)", 100, step: 1);
        minimum.AccessibleDescription = "Sets the lowest output strength after input range, deadzone, and gain.";
        maximum.AccessibleDescription = "Sets the highest output strength after input range, deadzone, and gain.";
        var mode = new HubDropDown
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "Expression smoothing"
        };
        mode.Items.AddRange(["Off", "Fixed", "Adaptive (One Euro)"]);
        ConfigureDropDown(mode);
        var smoothing = FilterNumber("Smoothing time (ms)", VrchatTrackingFilterRule.MaximumSmoothing, step: 10);
        smoothing.Minimum = 1;
        var cutoff = FilterNumber("Minimum cutoff (Hz)", 2, step: 1);
        cutoff.DecimalPlaces = 2;
        cutoff.Minimum = .01m;
        cutoff.Increment = .05m;
        cutoff.AccessibleDescription = "A lower cutoff steadies small movements and increases lag.";
        var responsiveness = FilterNumber("Responsiveness", 1, step: 1);
        responsiveness.DecimalPlaces = 2;
        responsiveness.Increment = .05m;
        responsiveness.AccessibleDescription = "Higher responsiveness reduces lag during fast movements.";
        var status = Info("");
        var tips = new ToolTip();
        card.Disposed += (_, _) => tips.Dispose();
        foreach (var control in new[] { gain, deadzone, inputMinimum, inputMaximum, minimum, maximum, cutoff, responsiveness })
            tips.SetToolTip(control, control.AccessibleDescription);
        var actions = new BufferedFlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Margin = Padding.Empty
        };
        var apply = PrimaryButton("Apply filter");
        apply.Enabled = true;
        var revert = SecondaryButton("Discard edits");
        revert.Enabled = true;
        var reset = ActionButton("Reset filter", (_, _) =>
        {
            if (target.SelectedItem is VrchatTrackingFilterTarget selected)
                Report(SetTrackingFilter(selected.Id, VrchatTrackingFilterRule.Default), "Filter reset.");
        });
        apply.Margin = revert.Margin = reset.Margin;
        actions.Controls.Add(apply);
        actions.Controls.Add(reset);
        var picker = FilterFields(210);
        AddFilterField(picker, "Apply to", scope, 0);
        var targetLabel = AddFilterField(picker, "Expression group", target, 1);
        card.Controls.Add(picker);
        card.Controls.Add(targetHelp);
        card.Controls.Add(enabled);

        var fields = FilterFields(210);
        var gainLabel = AddFilterField(fields, gain.AccessibleName!, gain, 0);
        var deadzoneLabel = AddFilterField(fields, deadzone.AccessibleName!, deadzone, 1);
        AddFilterField(fields, "Smoothing", mode, 2);
        var fixedLabel = AddFilterField(fields, smoothing.AccessibleName!, smoothing, 3);
        var smoothingHelp = Info("");
        smoothingHelp.Margin = new Padding(0, 0, 0, 6);
        card.Controls.Add(fields);
        card.Controls.Add(smoothingHelp);

        var advanced = FilterFields(210);
        var inputMinimumLabel = AddFilterField(advanced, "Start of input range (%)", inputMinimum, 0);
        var inputMaximumLabel = AddFilterField(advanced, "Full strength at (%)", inputMaximum, 1);
        AddFilterField(advanced, "Output bounds (%)", FilterRange(minimum, maximum), 2);
        var cutoffLabel = AddFilterField(advanced, cutoff.AccessibleName!, cutoff, 3);
        var responsivenessLabel = AddFilterField(advanced, responsiveness.AccessibleName!, responsiveness, 4);
        var disclosure = DisclosureButton("Show advanced tuning");
        disclosure.Margin = new Padding(0, 2, 8, 4);
        bool advancedOpen = false;
        void SetAdvanced(bool expanded)
        {
            advancedOpen = expanded;
            advanced.Visible = expanded;
            disclosure.Text = expanded ? "Hide advanced tuning" : "Show advanced tuning";
            disclosure.AccessibleName = disclosure.Text;
        }
        disclosure.Click += (_, _) => SetAdvanced(!advancedOpen);
        SetAdvanced(false);
        card.Controls.Add(disclosure);
        card.Controls.Add(advanced);
        card.Controls.Add(actions);
        card.Controls.Add(status);

        // Switching targets is navigation. Only Apply and Reset commit changes.
        var drafts = new Dictionary<string, VrchatTrackingFilterRule>();
        bool loading = false;
        revert.Click += (_, _) =>
        {
            if (target.SelectedItem is not VrchatTrackingFilterTarget selected) return;
            drafts.Remove(selected.Id);
            LoadTarget();
        };
        actions.Controls.Add(revert);

        VrchatTrackingFilterRule ReadEditor(string id) => new(enabled.Checked, (int)gain.Value, (int)deadzone.Value,
            mode.SelectedIndex == 1 ? (int)smoothing.Value : TrackingFilters.Get(id).Smoothing,
            (int)minimum.Value, (int)maximum.Value, (int)inputMinimum.Value, (int)inputMaximum.Value,
            mode.SelectedIndex switch
            {
                1 => VrchatTrackingSmoothing.Fixed,
                2 => VrchatTrackingSmoothing.Adaptive,
                _ => VrchatTrackingSmoothing.Off
            }, (int)(cutoff.Value * 100), (int)(responsiveness.Value * 100));

        void ShowDraft(bool pending)
        {
            revert.Visible = pending;
            status.Text = pending ? "Changes pending. Apply this filter to save them." : "";
            status.ForeColor = Warning;
            status.Visible = pending;
        }

        void Edited(object? sender, EventArgs args)
        {
            if (loading || target.SelectedItem is not VrchatTrackingFilterTarget selected) return;
            var rule = ReadEditor(selected.Id);
            bool pending = rule != TrackingFilters.Get(selected.Id);
            if (pending) drafts[selected.Id] = rule;
            else drafts.Remove(selected.Id);
            ShowDraft(pending);
            preview.ShowExample(selected, rule);
        }

        void LoadTarget()
        {
            if (target.SelectedItem is not VrchatTrackingFilterTarget selected) return;
            var copy = DescribeFilter(selected.Id);
            targetHelp.Text = copy.Guidance;
            targetHelp.Visible = copy.Guidance.Length > 0;
            gain.AccessibleName = gainLabel.Text = copy.Strength + " (%)";
            deadzone.AccessibleName = deadzoneLabel.Text = copy.Threshold + " (%)";
            inputMinimum.AccessibleName = inputMinimumLabel.Text = copy.InputStart + " (%)";
            inputMaximum.AccessibleName = inputMaximumLabel.Text = copy.InputFull + " (%)";
            loading = true;
            var rule = drafts.GetValueOrDefault(selected.Id) ?? TrackingFilters.Get(selected.Id);
            enabled.Checked = rule.Enabled;
            gain.Value = rule.Gain;
            deadzone.Value = rule.Deadzone;
            inputMinimum.Value = rule.InputMinimum;
            inputMaximum.Value = rule.InputMaximum;
            smoothing.Value = rule.Smoothing > 0 ? rule.Smoothing : 100;
            minimum.Value = rule.Minimum;
            maximum.Value = rule.Maximum;
            cutoff.Value = rule.Cutoff / 100m;
            responsiveness.Value = rule.Responsiveness / 100m;
            mode.SelectedIndex = rule.SmoothingMode switch
            {
                VrchatTrackingSmoothing.Fixed => 1,
                VrchatTrackingSmoothing.Adaptive => 2,
                _ => 0
            };
            loading = false;
            ShowDraft(drafts.ContainsKey(selected.Id));
            preview.ShowExample(selected, rule);
        }

        void Report(bool saved, string success)
        {
            status.Text = saved ? success : "Could not save filter. See Activity for details.";
            status.ForeColor = saved ? Good : Bad;
            status.Visible = true;
        }

        scope.SelectedIndexChanged += (_, _) =>
        {
            bool group = scope.SelectedIndex == 0;
            targetLabel.Text = group ? "Expression group" : "Expression";
            var choices = group ? VrchatTrackingFilterTargets.Groups : VrchatTrackingFilterTargets.Expressions;
            target.BeginUpdate();
            try
            {
                target.Items.Clear();
                target.Items.AddRange(choices.Cast<object>().ToArray());
                target.SelectedIndex = 0;
            }
            finally { target.EndUpdate(); }
        };
        mode.SelectedIndexChanged += (_, _) =>
        {
            smoothing.Visible = fixedLabel.Visible = mode.SelectedIndex == 1;
            bool adaptive = mode.SelectedIndex == 2;
            cutoff.Visible = cutoffLabel.Visible = adaptive;
            responsiveness.Visible = responsivenessLabel.Visible = adaptive;
            smoothingHelp.Text = mode.SelectedIndex switch
            {
                1 => "Fixed smoothing softens movements at a steady rate. A longer time adds more delay.",
                2 => "Adaptive smoothing steadies slow motion and responds faster to quick movements.",
                _ => ""
            };
            smoothingHelp.Visible = smoothingHelp.Text.Length > 0;
        };
        target.SelectedIndexChanged += (_, _) => LoadTarget();
        apply.Click += (_, _) =>
        {
            if (target.SelectedItem is not VrchatTrackingFilterTarget selected) return;
            int inputLow = (int)inputMinimum.Value;
            int inputHigh = (int)inputMaximum.Value;
            if (inputLow >= inputHigh)
            {
                SetAdvanced(true);
                status.Text = "The start of the input range must be below the full response.";
                status.ForeColor = Bad;
                status.Visible = true;
                inputMinimum.Focus();
                return;
            }
            if (minimum.Value > maximum.Value)
            {
                SetAdvanced(true);
                status.Text = "The lower output bound must be at or below the upper bound.";
                status.ForeColor = Bad;
                status.Visible = true;
                minimum.Focus();
                return;
            }
            var rule = ReadEditor(selected.Id);
            Report(SetTrackingFilter(selected.Id, rule), rule.Enabled ? "Filter enabled for Direct VRChat." : "Filter saved and disabled.");
        };
        TrackingFilterChanged += (changed, browShortcut) =>
        {
            if (browShortcut && drafts.TryGetValue(changed, out var pending))
            {
                var saved = TrackingFilters.Get(changed);
                var merged = pending with { Enabled = saved.Enabled, Gain = saved.Gain };
                if (merged != saved) drafts[changed] = merged;
                else drafts.Remove(changed);
            }
            else drafts.Remove(changed);
            if (target.SelectedItem is VrchatTrackingFilterTarget selected && changed == selected.Id)
                LoadTarget();
        };
        enabled.CheckedChanged += Edited;
        mode.SelectedIndexChanged += Edited;
        foreach (var field in new[] { gain, deadzone, inputMinimum, inputMaximum, minimum, maximum, cutoff, responsiveness, smoothing })
            field.ValueChanged += Edited;
        workspace.ColumnCount = workspace.RowCount = 2;
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        workspace.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        workspace.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        workspace.Controls.Add(card, 1, 0);
        workspace.Controls.Add(preview, 1, 1);
        bool sideBySide = false;
        workspace.ClientSizeChanged += (_, _) =>
        {
            int width = workspace.ClientSize.Width - workspace.Padding.Horizontal;
            bool wide = width >= workspace.LogicalToDeviceUnits(848);
            if (wide == sideBySide) return;
            sideBySide = wide;
            workspace.SuspendLayout();
            workspace.ColumnStyles[0].Width = wide ? workspace.LogicalToDeviceUnits(548) : 0;
            if (wide) workspace.SetColumn(card, 0);
            workspace.SetRow(preview, wide ? 0 : 1);
            if (!wide) workspace.SetColumn(card, 1);
            preview.Margin = new Padding(0, workspace.LogicalToDeviceUnits(wide ? 64 : 14), 0, 0);
            workspace.ResumeLayout(true);
        };
        scope.SelectedIndex = 0;
        return workspace;
    }

    private sealed record FilterCopy(string Strength, string Threshold, string InputStart, string InputFull, string Guidance);

    private static FilterCopy DescribeFilter(string target) => target switch
    {
        _ when target is VrchatTrackingFilterTargets.LeftBrow or VrchatTrackingFilterTargets.RightBrow ||
            target.StartsWith("Brow", StringComparison.Ordinal) =>
            new("Brow strength", "Ignore small motions", "Resting brow level", "Full brow movement",
                "Tune the brow from relaxed to fully raised or lowered."),
        "blinks" or VrchatTrackingFilterTargets.LeftOpenness or VrchatTrackingFilterTargets.RightOpenness =>
            new("Blink strength", "Ignore small closes", "Blink starts at", "Full close at",
                "Blink strength runs from fully open to fully closed. Raise the strength to reach a full close sooner."),
        "pupils" or VrchatTrackingFilterTargets.LeftPupil or VrchatTrackingFilterTargets.RightPupil =>
            new("Response strength", "Ignore small changes", "Start of size change", "Full size change",
                "Adjust changes from neutral pupil size. The same controls apply to dilation and constriction."),
        "TongueOut" =>
            new("Extension strength", "Ignore small extensions", "Extension starts at", "Full extension",
                "Keep the threshold low to preserve short tongue-tip extensions."),
        "TongueUp" or "TongueDown" or "TongueLeft" or "TongueRight" or
            "TongueBendDown" or "TongueCurlUp" or "TongueTwistLeft" or "TongueTwistRight" =>
            new("Direction strength", "Ignore small shifts", "Direction starts at", "Full direction",
                "Keep the threshold low to preserve subtle tongue-tip direction changes."),
        "tongue" =>
            new("Tongue strength", "Ignore small motions", "Tongue starts at", "Full tongue movement",
                "This group covers extension, direction, and shape. A higher threshold can hide subtle tongue-tip motion."),
        _ when target.StartsWith("Tongue", StringComparison.Ordinal) =>
            new("Tongue shape strength", "Ignore small changes", "Shape starts at", "Full shape strength", ""),
        "JawOpen" =>
            new("Jaw opening strength", "Ignore small openings", "Opening starts at", "Full opening", ""),
        "jaw" or "JawLeft" or "JawRight" or "JawForward" =>
            new("Jaw strength", "Ignore small motions", "Jaw motion starts at", "Full jaw movement", ""),
        "eye-squint-wide" or "EyeSquintLeft" or "EyeSquintRight" or "EyeWideLeft" or "EyeWideRight" =>
            new("Lid expression strength", "Ignore small motions", "Lid motion starts at", "Full lid movement",
                "Adjust the squint or wide-eye expression."),
        _ => new("Expression strength", "Ignore small movements", "Expression starts at", "Full expression", "")
    };

    private Control BuildBrowSensitivityControl()
    {
        var fields = FilterFields();
        var left = FilterNumber("Left brow gain (%)", VrchatTrackingFilterRule.MaximumGain, step: 5);
        var right = FilterNumber("Right brow gain (%)", VrchatTrackingFilterRule.MaximumGain, step: 5);
        AddFilterField(fields, left.AccessibleName!, left, 0);
        AddFilterField(fields, right.AccessibleName!, right, 1);
        var help = Info("Per-side gain applies to Direct VRChat output. View the full brow filters on the Filters page.");
        help.Margin = new Padding(0, 4, 0, 6);
        fields.Controls.Add(help, 0, 2);
        fields.SetColumnSpan(help, 2);
        BindBrowGain(left, VrchatTrackingFilterTargets.LeftBrow);
        BindBrowGain(right, VrchatTrackingFilterTargets.RightBrow);
        return fields;
    }

    private void BindBrowGain(NumericUpDown input, string target)
    {
        bool updating = false;
        void Refresh()
        {
            var rule = TrackingFilters.Get(target);
            updating = true;
            try { input.Value = rule.Enabled ? rule.Gain : 100; }
            finally { updating = false; }
        }
        Refresh();
        input.ValueChanged += (_, _) =>
        {
            if (updating) return;
            var rule = TrackingFilters.Get(target);
            if (!SetTrackingFilter(target, rule with { Enabled = true, Gain = (int)input.Value }, browShortcut: true))
                Refresh();
        };
        TrackingFilterChanged += (changed, _) => { if (changed == target) Refresh(); };
    }

    private static NumericUpDown FilterNumber(string name, int maximum, int step) => new()
    {
        AccessibleName = name, Minimum = 0, Maximum = maximum, Increment = step,
        BorderStyle = BorderStyle.FixedSingle, BackColor = Inset, ForeColor = TextPrimary,
        Width = 100, Anchor = AnchorStyles.Left, Margin = new Padding(0, 3, 0, 3)
    };

    private static Control FilterRange(NumericUpDown minimum, NumericUpDown maximum)
    {
        var range = new BufferedFlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false, Margin = Padding.Empty
        };
        minimum.Width = maximum.Width = 66;
        range.Controls.Add(minimum);
        var separator = FieldLabel("to");
        separator.Dock = DockStyle.None;
        separator.Anchor = AnchorStyles.None;
        separator.Margin = new Padding(5, 0, 5, 0);
        range.Controls.Add(separator);
        range.Controls.Add(maximum);
        return range;
    }

    private static TableLayoutPanel FilterFields(int labelWidth = 170)
    {
        var fields = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, MaximumSize = new Size(520, 0), Margin = new Padding(0, 0, 0, 8)
        };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, labelWidth));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return fields;
    }

    private static Label AddFilterField(TableLayoutPanel fields, string text, Control input, int row)
    {
        var label = FieldLabel(text);
        fields.Controls.Add(label, 0, row);
        fields.Controls.Add(input, 1, row);
        return label;
    }
}
