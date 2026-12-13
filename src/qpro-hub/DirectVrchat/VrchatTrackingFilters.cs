using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace QproFaceTracking.Hub;

internal enum VrchatTrackingSmoothing { Fixed, Off, Adaptive }

internal sealed record VrchatTrackingFilterRule(bool Enabled = false, int Gain = 100, int Deadzone = 0,
    int Smoothing = 0, int Minimum = 0, int Maximum = 100, int InputMinimum = 0, int InputMaximum = 100,
    VrchatTrackingSmoothing SmoothingMode = VrchatTrackingSmoothing.Fixed, int Cutoff = 100, int Responsiveness = 50)
{
    internal static readonly VrchatTrackingFilterRule Default = new(SmoothingMode: VrchatTrackingSmoothing.Off);
    internal static readonly VrchatTrackingFilterRule Identity = Default with { Enabled = true };
    internal const int MaximumGain = 300;
    internal const int MaximumSmoothing = 500;
    internal const int MaximumCutoff = 200;

    internal bool IsIdentity => Gain == 100 && Deadzone == 0 && Minimum == 0 && Maximum == 100 &&
        InputMinimum == 0 && InputMaximum == 100 && SmoothingMode == VrchatTrackingSmoothing.Off;

    internal VrchatTrackingFilterRule Bounded()
    {
        int minimum = Math.Clamp(Minimum, 0, 100);
        int inputMinimum = Math.Clamp(InputMinimum, 0, 100);
        int inputMaximum = Math.Clamp(InputMaximum, 0, 100);
        if (inputMinimum >= inputMaximum)
            (inputMinimum, inputMaximum) = (0, 100);
        // Existing settings stored the fixed time in milliseconds without a mode.
        int smoothing = Math.Clamp(Smoothing, 0, MaximumSmoothing);
        var mode = SmoothingMode switch
        {
            VrchatTrackingSmoothing.Adaptive => VrchatTrackingSmoothing.Adaptive,
            VrchatTrackingSmoothing.Fixed when smoothing > 0 => VrchatTrackingSmoothing.Fixed,
            _ => VrchatTrackingSmoothing.Off
        };
        return this with
        {
            Gain = Math.Clamp(Gain, 0, MaximumGain),
            Deadzone = Math.Clamp(Deadzone, 0, 100),
            Smoothing = smoothing,
            Minimum = minimum,
            Maximum = Math.Clamp(Maximum, minimum, 100),
            InputMinimum = inputMinimum,
            InputMaximum = inputMaximum,
            SmoothingMode = mode,
            Cutoff = Math.Clamp(Cutoff, 1, MaximumCutoff),
            Responsiveness = Math.Clamp(Responsiveness, 0, 100)
        };
    }
}

internal sealed record VrchatTrackingFilterTarget(string Id, string Label, IReadOnlyList<string> Channels)
{
    public override string ToString() => Label;
}

internal static class VrchatTrackingFilterTargets
{
    internal const string LeftBrow = "left-brow";
    internal const string RightBrow = "right-brow";
    internal const string LeftOpenness = "EyeLeftOpenness";
    internal const string RightOpenness = "EyeRightOpenness";
    internal const string LeftPupil = "EyeLeftPupil";
    internal const string RightPupil = "EyeRightPupil";

    internal static readonly IReadOnlyList<(string Positive, string Negative)> TongueAxes =
    [
        ("TongueUp", "TongueDown"), ("TongueRight", "TongueLeft"),
        ("TongueCurlUp", "TongueBendDown"), ("TongueFlat", "TongueSquish"),
        ("TongueTwistRight", "TongueTwistLeft")
    ];

    // These are strength channels supplied by VrchatFaceSource. Gaze has its
    // own filter so anatomical unit vectors and legacy angles remain independent.
    internal static readonly IReadOnlyList<VrchatTrackingFilterTarget> Groups =
    [
        new(LeftBrow, "Left eyebrow", ["BrowInnerUpLeft", "BrowOuterUpLeft", "BrowPinchLeft", "BrowLowererLeft"]),
        new(RightBrow, "Right eyebrow", ["BrowInnerUpRight", "BrowOuterUpRight", "BrowPinchRight", "BrowLowererRight"]),
        new("blinks", "Blinks", [LeftOpenness, RightOpenness]),
        new("eye-squint-wide", "Eye squint and wide", ["EyeSquintLeft", "EyeSquintRight", "EyeWideLeft", "EyeWideRight"]),
        new("pupils", "Pupils", [LeftPupil, RightPupil]),
        new("cheeks", "Cheeks", ["CheekSquintLeft", "CheekSquintRight", "CheekPuffLeft", "CheekPuffRight", "CheekSuckLeft", "CheekSuckRight"]),
        new("jaw", "Jaw", ["JawOpen", "JawLeft", "JawRight", "JawForward"]),
        new("mouth", "Mouth and lips",
        [
            "MouthClosed", "MouthRaiserLower", "MouthRaiserUpper", "MouthDimpleLeft", "MouthDimpleRight",
            "MouthFrownLeft", "MouthFrownRight", "MouthPressLeft", "MouthPressRight", "MouthStretchLeft", "MouthStretchRight",
            "MouthTightenerLeft", "MouthTightenerRight", "MouthLowerDownLeft", "MouthLowerDownRight",
            "MouthUpperLeft", "MouthLowerLeft", "MouthUpperRight", "MouthLowerRight",
            "MouthCornerPullLeft", "MouthCornerSlantLeft", "MouthCornerPullRight", "MouthCornerSlantRight",
            "MouthUpperUpLeft", "MouthUpperUpRight", "MouthUpperDeepenLeft", "MouthUpperDeepenRight",
            "LipFunnelLowerLeft", "LipFunnelUpperLeft", "LipFunnelLowerRight", "LipFunnelUpperRight",
            "LipPuckerUpperLeft", "LipPuckerLowerLeft", "LipPuckerUpperRight", "LipPuckerLowerRight",
            "LipSuckLowerLeft", "LipSuckLowerRight", "LipSuckUpperLeft", "LipSuckUpperRight"
        ]),
        new("nose", "Nose", ["NoseSneerLeft", "NoseSneerRight"]),
        new("tongue", "Tongue",
        [
            "TongueOut", "TongueUp", "TongueDown", "TongueLeft", "TongueRight", "TongueRoll",
            "TongueBendDown", "TongueCurlUp", "TongueSquish", "TongueFlat", "TongueTwistLeft", "TongueTwistRight"
        ])
    ];

    internal static readonly IReadOnlyList<VrchatTrackingFilterTarget> Expressions = Groups
        .SelectMany(group => group.Channels)
        .Select(channel => new VrchatTrackingFilterTarget(channel, channel switch
        {
            LeftOpenness => "Blink left",
            RightOpenness => "Blink right",
            LeftPupil => "Pupil left",
            RightPupil => "Pupil right",
            _ => channel[0] + Regex.Replace(channel[1..], "([A-Z])", " $1").ToLowerInvariant()
        }, [channel]))
        .OrderBy(target => target.Label, StringComparer.Ordinal)
        .ToArray();

    internal static readonly FrozenSet<string> Ids = Groups.Concat(Expressions)
        .Select(target => target.Id).ToFrozenSet(StringComparer.Ordinal);
}

internal sealed class VrchatTrackingFilterSettings
{
    internal static readonly VrchatTrackingFilterSettings Empty = new([]);
    internal IReadOnlyDictionary<string, VrchatTrackingFilterRule> Rules { get; }
    internal IReadOnlyDictionary<string, VrchatTrackingFilterRule> ActiveChannels { get; }
    internal IReadOnlyList<(string Positive, string Negative)> ActiveTongueAxes { get; }

    internal VrchatTrackingFilterSettings(IEnumerable<KeyValuePair<string, VrchatTrackingFilterRule>> rules)
    {
        var bounded = new Dictionary<string, VrchatTrackingFilterRule>(StringComparer.Ordinal);
        foreach (var (target, rule) in rules)
        {
            if (!VrchatTrackingFilterTargets.Ids.Contains(target) || rule is null) continue;
            var safe = rule.Bounded();
            if (safe != VrchatTrackingFilterRule.Default) bounded[target] = safe;
        }
        Rules = bounded.ToFrozenDictionary(StringComparer.Ordinal);

        var active = new Dictionary<string, VrchatTrackingFilterRule>(StringComparer.Ordinal);
        foreach (var target in VrchatTrackingFilterTargets.Groups.Concat(VrchatTrackingFilterTargets.Expressions))
        {
            if (!bounded.TryGetValue(target.Id, out var rule) || !rule.Enabled) continue;
            foreach (string channel in target.Channels)
                active[channel] = rule;
        }
        ActiveChannels = active.Where(entry => !entry.Value.IsIdentity)
            .ToFrozenDictionary(StringComparer.Ordinal);
        ActiveTongueAxes = VrchatTrackingFilterTargets.TongueAxes.Where(axis =>
            ActiveChannels.ContainsKey(axis.Positive) || ActiveChannels.ContainsKey(axis.Negative)).ToArray();
    }

    internal VrchatTrackingFilterRule Get(string target) => Rules.GetValueOrDefault(target, VrchatTrackingFilterRule.Default);

    internal VrchatTrackingFilterSettings With(string target, VrchatTrackingFilterRule rule)
    {
        rule = rule.Bounded();
        if (Get(target) == rule) return this;
        var next = new Dictionary<string, VrchatTrackingFilterRule>(Rules, StringComparer.Ordinal) { [target] = rule };
        return new(next);
    }
}

// A Direct session owns one instance and its channel history.
internal sealed class VrchatTrackingFilters(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, Sample> _history = new(StringComparer.Ordinal);
    private VrchatTrackingFilterSettings _lastSettings = VrchatTrackingFilterSettings.Empty;
    private VrchatExpressionSources _sources;
    private readonly record struct Sample(float Value, double Speed, long Time);

    internal void Reset() => _history.Clear();

    internal IReadOnlyDictionary<string, float> Apply(IReadOnlyDictionary<string, float> frame,
        VrchatTrackingFilterSettings settings, VrchatExpressionSources sources = default)
    {
        if (_sources != sources)
        {
            if (_sources.Adjustments != sources.Adjustments) Reset();
            // A camera handover should not interrupt unrelated native expressions.
            if (_sources.LeftPupil != sources.LeftPupil) _history.Remove(VrchatTrackingFilterTargets.LeftPupil);
            if (_sources.RightPupil != sources.RightPupil) _history.Remove(VrchatTrackingFilterTargets.RightPupil);
            if (_sources.Tongue != sources.Tongue)
            {
                foreach (string channel in VrchatTrackingFilterTargets.Groups.Single(group => group.Id == "tongue").Channels)
                    _history.Remove(channel);
                // Camera tongue also contributes lip closure and jaw continuity.
                _history.Remove("MouthClosed");
                _history.Remove("JawOpen");
            }
            _sources = sources;
        }
        if (!ReferenceEquals(settings, _lastSettings))
        {
            foreach (var (channel, rule) in _lastSettings.ActiveChannels)
                if (!settings.ActiveChannels.TryGetValue(channel, out var next) || next != rule)
                    _history.Remove(channel);
            _lastSettings = settings;
        }

        if (settings.ActiveChannels.Count == 0) return frame;

        long now = _time.GetTimestamp();
        Dictionary<string, float>? result = null;
        Dictionary<string, float> Edit() => result ??= new(frame, StringComparer.Ordinal);
        foreach (var (channel, rule) in settings.ActiveChannels)
        {
            if (!frame.TryGetValue(channel, out float raw))
            {
                _history.Remove(channel);
                continue;
            }
            if (!float.IsFinite(raw))
            {
                _history.Remove(channel);
                Edit().Remove(channel);
                continue;
            }

            // Openness starts at 1, while pupil excursions are signed around
            // 0.5. Apply the strength controls relative to those neutral poses.
            bool blink = channel is VrchatTrackingFilterTargets.LeftOpenness or VrchatTrackingFilterTargets.RightOpenness;
            bool pupil = channel is VrchatTrackingFilterTargets.LeftPupil or VrchatTrackingFilterTargets.RightPupil;
            float bounded = Math.Clamp(raw, 0, 1);
            float strength = pupil ? 2 * bounded - 1 : blink ? 1 - bounded : bounded;
            float deadzone = rule.Deadzone / 100f;
            float magnitude = Math.Abs(strength);
            if (rule.InputMinimum != 0 || rule.InputMaximum != 100)
                magnitude = Math.Clamp((magnitude * 100 - rule.InputMinimum) / (rule.InputMaximum - rule.InputMinimum), 0, 1);
            float aboveDeadzone = magnitude > deadzone ? (magnitude - deadzone) / (1 - deadzone) : 0;
            float target = Math.Clamp(aboveDeadzone * (rule.Gain / 100f), rule.Minimum / 100f, rule.Maximum / 100f);
            if (pupil) target = aboveDeadzone == 0 ? .5f : .5f + .5f * MathF.CopySign(target, strength);

            if (rule.SmoothingMode != VrchatTrackingSmoothing.Off)
                target = Smooth(channel, target, rule, now);

            float filtered = blink ? 1 - target : target;
            if (filtered != raw) Edit()[channel] = filtered;
        }
        // An axis can cross zero while its old direction is still easing
        // out. Recombine the strengths before encoding either output route.
        var values = (IReadOnlyDictionary<string, float>?)result ?? frame;
        foreach (var (positive, negative) in settings.ActiveTongueAxes)
        {
            if (!values.TryGetValue(positive, out float first) || first <= 0 || !float.IsFinite(first) ||
                !values.TryGetValue(negative, out float second) || second <= 0 || !float.IsFinite(second))
                continue;
            float axis = Math.Min(first, 1) - Math.Min(second, 1);
            Edit()[positive] = Math.Max(0, axis);
            Edit()[negative] = Math.Max(0, -axis);
        }
        return result ?? frame;
    }

    private float Smooth(string channel, float target, VrchatTrackingFilterRule rule, long now)
    {
        double speed = 0;
        if (_history.TryGetValue(channel, out var previous))
        {
            double elapsed = _time.GetElapsedTime(previous.Time, now).TotalSeconds;
            if (elapsed == 0) return previous.Value;
            if (elapsed is > 0 and <= .25)
            {
                if (rule.SmoothingMode == VrchatTrackingSmoothing.Adaptive)
                {
                    // 1€ filter, Casiez, Roussel and Vogel (CHI 2012).
                    // https://gery.casiez.net/publications/CHI2012-casiez.pdf
                    double movement = (target - previous.Value) / elapsed;
                    speed = previous.Speed + (movement - previous.Speed) * CutoffWeight(1, elapsed);
                    double cutoff = (rule.Cutoff + rule.Responsiveness * Math.Abs(speed)) / 100;
                    target = float.Lerp(previous.Value, target, (float)CutoffWeight(cutoff, elapsed));
                }
                else
                {
                    float alpha = (float)(1 - Math.Exp(-1000 * elapsed / rule.Smoothing));
                    target = float.Lerp(previous.Value, target, alpha);
                }
            }
        }
        _history[channel] = new(target, speed, now);
        return target;
    }

    private static double CutoffWeight(double frequency, double elapsed)
    {
        double factor = 2 * Math.PI * frequency * elapsed;
        return factor / (1 + factor);
    }
}
