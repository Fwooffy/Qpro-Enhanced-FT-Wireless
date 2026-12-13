namespace Qpro.GazeBridge;

internal readonly record struct NativeLipWeights(
    float UpperUpLeft, float UpperDeepenLeft,
    float UpperUpRight, float UpperDeepenRight,
    float SuckUpperLeft, float SuckUpperRight);

internal sealed class NativeJawContinuity
{
    private const long BriefDropoutMs = 80;
    private long? _lastOpenAt;
    private float _lastOpenJaw;

    internal float? Resolve(bool nativeAvailable, float nativeJaw, bool cameraActive, float cameraTongueOut, long now)
    {
        if (!cameraActive)
        {
            Reset();
            return nativeAvailable ? nativeJaw : null;
        }
        // Observe the native jaw throughout this camera session, including
        // hidden-tongue frames immediately before extension. A real closure
        // replaces an open observation immediately; only missing frames bridge.
        if (nativeAvailable)
        {
            if (nativeJaw is >= .10f and <= 1.0f)
            {
                _lastOpenAt = now;
                _lastOpenJaw = nativeJaw;
            }
            else Reset();
            return nativeJaw;
        }

        // Reuse a measured jaw only while the current accepted camera tongue
        // is extended, for at most 80 ms from that native observation.
        if (cameraTongueOut is >= .12f and <= 1.0f &&
            _lastOpenAt is long observed && now >= observed && now - observed <= BriefDropoutMs)
            return _lastOpenJaw;
        Reset();
        return null;
    }

    internal void Reset() => _lastOpenAt = null;
}

internal static class NativeLipMapping
{
    // QPTO v1 flag bit 1 is optional; older producers do not request lip easing.
    internal const byte CameraMouthEvidenceFlag = 2;

    internal static float ClosureWithCameraTongue(float closure, float jawOpen, float tongueOut)
    {
        // MouthClosed closes the lips relative to JawOpen. An accepted camera
        // tongue with an open native jaw needs an aperture. Fade the correction
        // with extension and opening, so tiny tips and closing jaws stay natural.
        if (jawOpen is not (> .08f and <= 1.0f) || tongueOut is not (> .04f and <= 1.0f))
            return closure;
        float opening = Math.Clamp((jawOpen - .08f) / .16f, 0.0f, 1.0f);
        float extension = Math.Clamp((tongueOut - .04f) / .16f, 0.0f, 1.0f);
        return closure * (1.0f - opening * extension);
    }

    internal static NativeLipWeights FromFaceWeights(ReadOnlySpan<float> weights, NativeFaceSource source)
    {
        if (weights.Length < 70)
            throw new ArgumentException("Face weights must contain 70 expressions", nameof(weights));
        if (source is not (NativeFaceSource.VirtualDesktop or NativeFaceSource.SteamLink))
            throw new ArgumentOutOfRangeException(nameof(source));

        float upperUpLeft = MathF.Max(0.0f, weights[61] - weights[55]);
        float upperUpRight = MathF.Max(0.0f, weights[62] - weights[56]);
        // Steam Link's native module subtracts nose sneer a second time when
        // deriving MouthUpperDeepen; Virtual Desktop uses UpperUp for both.
        float upperDeepenLeft = source == NativeFaceSource.SteamLink
            ? MathF.Max(0.0f, upperUpLeft - weights[55]) : upperUpLeft;
        float upperDeepenRight = source == NativeFaceSource.SteamLink
            ? MathF.Max(0.0f, upperUpRight - weights[56]) : upperUpRight;
        // The native modules suppress upper lip suck using different inputs.
        float suckSuppressorLeft = source == NativeFaceSource.SteamLink ? weights[53] : weights[61];
        float suckSuppressorRight = source == NativeFaceSource.SteamLink ? weights[54] : weights[62];

        return new NativeLipWeights(
            upperUpLeft, upperDeepenLeft, upperUpRight, upperDeepenRight,
            MathF.Min(1.0f - MathF.Pow(suckSuppressorLeft, 1.0f / 6.0f), weights[45]),
            MathF.Min(1.0f - MathF.Pow(suckSuppressorRight, 1.0f / 6.0f), weights[47]));
    }
}
