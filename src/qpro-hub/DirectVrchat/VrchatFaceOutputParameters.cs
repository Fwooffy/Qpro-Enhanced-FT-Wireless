namespace QproFaceTracking.Hub;

internal sealed partial class VrchatFaceOutput
{
    private delegate float? Sample(IReadOnlyDictionary<string, float> values);

    private sealed record Expression(Sample Read, float Neutral = 0, bool Eye = false);

    // Wire order from https://creators.vrchat.com/avatars/face-tracking/osc/.
    // The first fourteen slots are derived from gaze, openness and pupil samples.
    private static readonly string[] NativeShapes =
    [
        "EyeSquintRight", "EyeSquintLeft", "EyeWideRight", "EyeWideLeft",
        "BrowPinchRight", "BrowPinchLeft", "BrowLowererRight", "BrowLowererLeft",
        "BrowInnerUpRight", "BrowInnerUpLeft", "BrowOuterUpRight", "BrowOuterUpLeft",
        "NasalDilationRight", "NasalDilationLeft", "NasalConstrictRight", "NasalConstrictLeft",
        "CheekSquintRight", "CheekSquintLeft", "CheekPuffRight", "CheekPuffLeft", "CheekSuckRight", "CheekSuckLeft",
        "JawOpen", "JawRight", "JawLeft", "JawForward", "JawBackward", "JawClench", "JawMandibleRaise", "MouthClosed",
        "LipSuckUpperRight", "LipSuckUpperLeft", "LipSuckLowerRight", "LipSuckLowerLeft", "LipSuckCornerRight", "LipSuckCornerLeft",
        "LipFunnelUpperRight", "LipFunnelUpperLeft", "LipFunnelLowerRight", "LipFunnelLowerLeft",
        "LipPuckerUpperRight", "LipPuckerUpperLeft", "LipPuckerLowerRight", "LipPuckerLowerLeft",
        "MouthUpperUpRight", "MouthUpperUpLeft", "MouthUpperDeepenRight", "MouthUpperDeepenLeft", "NoseSneerRight", "NoseSneerLeft",
        "MouthLowerDownRight", "MouthLowerDownLeft", "MouthUpperRight", "MouthUpperLeft", "MouthLowerRight", "MouthLowerLeft",
        "MouthCornerPullRight", "MouthCornerPullLeft", "MouthCornerSlantRight", "MouthCornerSlantLeft",
        "MouthFrownRight", "MouthFrownLeft", "MouthStretchRight", "MouthStretchLeft", "MouthDimpleRight", "MouthDimpleLeft",
        "MouthRaiserUpper", "MouthRaiserLower", "MouthPressRight", "MouthPressLeft", "MouthTightenerRight", "MouthTightenerLeft",
        "TongueOut", "TongueUp", "TongueDown", "TongueRight", "TongueLeft", "TongueRoll", "TongueBendDown", "TongueCurlUp",
        "TongueSquish", "TongueFlat", "TongueTwistRight", "TongueTwistLeft", "SoftPalateClose", "ThroatSwallow", "NeckFlexRight", "NeckFlexLeft",
    ];

    private static readonly IReadOnlyDictionary<string, Expression> Expressions = CreateExpressions();

    private static Dictionary<string, Expression> CreateExpressions()
    {
        var expressions = new Dictionary<string, Expression>(StringComparer.Ordinal);
        foreach (string shape in NativeShapes)
            expressions.Add(shape, new Expression(values => Strength(values, shape), Eye: shape.StartsWith("Eye", StringComparison.Ordinal)));

        void Add(string name, Sample read, float neutral = 0, bool eye = false) =>
            expressions.Add(name, new Expression(read, neutral, eye));

        Sample Channel(string name) => values => Strength(values, name);
        Sample Reader(string name) => expressions[name].Read;

        void AverageReaders(string name, Sample left, Sample right) =>
            Add(name, values => Average(left(values), right(values)));

        void AveragePair(string name) =>
            AverageReaders(name, Reader(name + "Left"), Reader(name + "Right"));

        void Axis(string name, string positive, string negative) =>
            Add(name, values => Difference(Strength(values, positive), Strength(values, negative)));

        float? Read(IReadOnlyDictionary<string, float> values, string name) => expressions[name].Read(values);

        foreach (string side in new[] { "Left", "Right" })
        {
            // Bind the channel names and derived readers once when the table is built.
            // A single avatar can request the same expression through several bindings per frame.
            string eyeX = "Eye" + side + "X";
            string eyeY = "Eye" + side + "Y";
            var openness = Channel("Eye" + side + "Openness");
            var pupil = Channel("Eye" + side + "Pupil");
            var wide = Reader("EyeWide" + side);
            int outward = side == "Right" ? 1 : -1;
            Add(eyeX, values => Angle(values, eyeX), eye: true);
            Add(eyeY, values => Angle(values, eyeY), eye: true);
            Add("EyeLookOut" + side, values => Positive(outward * Angle(values, eyeX)), eye: true);
            Add("EyeLookIn" + side, values => Positive(-outward * Angle(values, eyeX)), eye: true);
            Add("EyeLookUp" + side, values => Positive(Angle(values, eyeY)), eye: true);
            Add("EyeLookDown" + side, values => Positive(-Angle(values, eyeY)), eye: true);
            Add("EyeOpen" + side, openness, 1, true);
            Add("EyeClosed" + side, values => 1 - openness(values), eye: true);
            Add("EyeLid" + side, values =>
            {
                float? openValue = openness(values);
                float? wideValue = wide(values);
                return openValue.HasValue || wideValue.HasValue ? .75f * (openValue ?? 1) + .25f * (wideValue ?? 0) : null;
            }, .75f, true);
            // Camera pupil samples are scaled by the producer to the bridge's 0..10 mm range.
            Add("PupilDiameter" + side, pupil, .5f, true);
            Add("EyeDilation" + side, values => Positive(pupil(values) * 2 - 1), eye: true);
            Add("EyeConstrict" + side, values => Positive(1 - pupil(values) * 2), eye: true);
            Axis("CheekPuffSuck" + side, "CheekPuff" + side, "CheekSuck" + side);
            var outerBrow = Reader("BrowOuterUp" + side);
            var innerBrow = Reader("BrowInnerUp" + side);
            var lowerBrow = Reader("BrowLowerer" + side);
            var pinch = Reader("BrowPinch" + side);
            Sample browDown = values => Combine(lowerBrow(values), .75f, pinch(values), .25f);
            Add("BrowUp" + side, values => Combine(outerBrow(values), .60f, innerBrow(values), .40f));
            Add("BrowDown" + side, browDown);
            Add("BrowExpression" + side, values => Difference(Average(innerBrow(values), outerBrow(values)), browDown(values)));

            var pull = Reader("MouthCornerPull" + side);
            var slant = Reader("MouthCornerSlant" + side);
            var frown = Reader("MouthFrown" + side);
            var stretch = Reader("MouthStretch" + side);
            Sample smile = values => Combine(pull(values), .8f, slant(values), .2f);
            Sample sad = values => Maximum(frown(values), stretch(values));
            Add("MouthSmile" + side, smile);
            Add("MouthSad" + side, sad);
            Add("SmileFrown" + side, values => Difference(smile(values), frown(values)));
            Add("SmileSad" + side, values => Difference(smile(values), sad(values)));
            Axis("MouthCornerY" + side, "MouthCornerSlant" + side, "MouthFrown" + side);
            Axis("MouthTightenerStretch" + side, "MouthTightener" + side, "MouthStretch" + side);
            foreach (string lip in new[] { "Upper", "Lower" })
                Axis("LipSuckFunnel" + lip + side, "LipSuck" + lip + side, "LipFunnel" + lip + side);
        }

        Add("EyeX", values => AvailableAverage(Read(values, "EyeLeftX"), Read(values, "EyeRightX")), eye: true);
        Add("EyeY", values => AvailableAverage(Read(values, "EyeLeftY"), Read(values, "EyeRightY")), eye: true);
        Add("EyeOpen", values => AvailableAverage(Read(values, "EyeOpenLeft"), Read(values, "EyeOpenRight")), 1, true);
        Add("EyeClosed", values => 1 - Read(values, "EyeOpen"), eye: true);
        Add("EyeLid", values => AvailableAverage(Read(values, "EyeLidLeft"), Read(values, "EyeLidRight")), .75f, true);
        Add("EyeWide", values => Maximum(Read(values, "EyeWideLeft"), Read(values, "EyeWideRight")), eye: true);
        Add("EyeSquint", values => Maximum(Read(values, "EyeSquintLeft"), Read(values, "EyeSquintRight")), eye: true);
        Add("EyesSquint", values => Read(values, "EyeSquint"), eye: true);
        Add("PupilDiameter", values => AvailableAverage(Read(values, "PupilDiameterLeft"), Read(values, "PupilDiameterRight")), .5f, true);
        Add("PupilDilation", values => Read(values, "PupilDiameter"), .5f, true);

        Axis("JawX", "JawRight", "JawLeft");
        Axis("JawZ", "JawForward", "JawBackward");
        Axis("MouthUpperX", "MouthUpperRight", "MouthUpperLeft");
        Axis("MouthLowerX", "MouthLowerRight", "MouthLowerLeft");
        Axis("TongueX", "TongueRight", "TongueLeft");
        Axis("TongueY", "TongueUp", "TongueDown");
        // Match the VRCFT implementation where the reference table lists these two signs in reverse.
        Axis("TongueArchY", "TongueCurlUp", "TongueBendDown");
        Axis("TongueShape", "TongueFlat", "TongueSquish");

        foreach (string name in new[] { "BrowInnerUp", "BrowOuterUp", "CheekSquint", "CheekPuff", "CheekSuck", "NoseSneer", "MouthUpperUp", "MouthLowerDown", "MouthStretch", "MouthTightener", "MouthPress", "MouthDimple" })
            AveragePair(name);

        foreach (string name in new[] { "BrowUp", "BrowDown", "BrowExpression", "CheekPuffSuck", "MouthSmile", "MouthSad", "MouthCornerY", "MouthTightenerStretch", "SmileFrown", "SmileSad" })
            AverageReaders(name, Reader(name + "Left"), Reader(name + "Right"));

        Add("MouthX", values => Average(Read(values, "MouthUpperX"), Read(values, "MouthLowerX")));
        Add("MouthOpen", values => Average(Read(values, "MouthUpperUp"), Read(values, "MouthLowerDown")));
        foreach (string lip in new[] { "LipSuck", "LipFunnel", "LipPucker" })
        {
            AveragePair(lip + "Upper");
            AveragePair(lip + "Lower");
            AverageReaders(lip, Reader(lip + "Upper"), Reader(lip + "Lower"));
        }

        Add("LipPuckerRight", values => Average(Strength(values, "LipPuckerUpperRight"), Strength(values, "LipPuckerLowerRight")));
        Add("LipPuckerLeft", values => Average(Strength(values, "LipPuckerUpperLeft"), Strength(values, "LipPuckerLowerLeft")));
        foreach (string lip in new[] { "Upper", "Lower" })
        {
            var suck = Reader("LipSuck" + lip);
            var funnel = Reader("LipFunnel" + lip);
            Add("LipSuckFunnel" + lip, values => Difference(suck(values), funnel(values)));
        }

        return expressions;
    }

    private static float? Finite(IReadOnlyDictionary<string, float> values, string name) =>
        values.TryGetValue(name, out float value) && float.IsFinite(value) ? value : null;

    private static float? Strength(IReadOnlyDictionary<string, float> values, string name) =>
        Finite(values, name) is float value ? Math.Clamp(value, 0, 1) : null;

    private static float? Angle(IReadOnlyDictionary<string, float> values, string name) =>
        Finite(values, name) is float radians ? Math.Clamp(radians, -1, 1) : null;

    private static float? Positive(float? value) => value.HasValue ? Math.Max(0, value.Value) : null;

    private static float? Combine(float? first, float firstWeight, float? second, float secondWeight) =>
        first.HasValue || second.HasValue ? first.GetValueOrDefault() * firstWeight + second.GetValueOrDefault() * secondWeight : null;

    private static float? Difference(float? positive, float? negative) => Combine(positive, 1, negative, -1);

    private static float? Average(float? first, float? second) => Combine(first, .5f, second, .5f);

    private static float? AvailableAverage(float? first, float? second) => first.HasValue && second.HasValue ? Average(first, second) : first ?? second;

    private static float? Maximum(float? first, float? second) => first.HasValue && second.HasValue ? Math.Max(first.Value, second.Value) : first ?? second;
}
