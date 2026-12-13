using System.Numerics;

namespace QproFaceTracking.Hub;

// The direct writer owns this state. Each physical direction and each historical
// avatar angle lane remains independent; those two conventions are not identical.
internal sealed class VrchatGazeSmoothing(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lane[] _directions = [new(), new()];
    private readonly Lane[] _angles = [new(), new()];
    private int _amount;

    private sealed class Lane
    {
        internal Vector3? Value;
        internal long Timestamp;
    }

    internal void Reset()
    {
        foreach (var lane in _directions.Concat(_angles)) lane.Value = null;
    }

    internal IReadOnlyDictionary<string, float> Apply(IReadOnlyDictionary<string, float> frame, int amount)
    {
        amount = Math.Clamp(amount, 0, 100);
        if (_amount != amount) { Reset(); _amount = amount; }
        // Preserve every value, including historical gaze conventions, exactly.
        if (amount == 0) return frame;

        var result = new Dictionary<string, float>(frame, StringComparer.Ordinal);
        long now = _time.GetTimestamp();
        for (int i = 0; i < 2; i++)
        {
            string eye = i == 0 ? "EyeLeft" : "EyeRight";
            if (Finite(frame, eye + "DirectionX", out float x) && Finite(frame, eye + "DirectionY", out float y)
                && Finite(frame, eye + "DirectionZ", out float z) && Unit(new(x, y, z)) is Vector3 direction)
            {
                Vector3 filtered = Filter(_directions[i], direction, amount, now, unit: true);
                result[eye + "DirectionX"] = filtered.X;
                result[eye + "DirectionY"] = filtered.Y;
                result[eye + "DirectionZ"] = filtered.Z;
            }
            else
            {
                _directions[i].Value = null;
                result.Remove(eye + "DirectionX");
                result.Remove(eye + "DirectionY");
                result.Remove(eye + "DirectionZ");
            }

            if (Finite(frame, eye + "X", out x) && Finite(frame, eye + "Y", out y))
            {
                Vector3 filtered = Filter(_angles[i], new(x, y, 0), amount, now, unit: false);
                result[eye + "X"] = filtered.X;
                result[eye + "Y"] = filtered.Y;
            }
            else
            {
                _angles[i].Value = null;
                result.Remove(eye + "X");
                result.Remove(eye + "Y");
            }
        }
        // Do not reinterpret rejected anatomical vectors as historical angles.
        // That fallback is reserved for genuinely angle-only producers.
        if ((frame.ContainsKey("EyeLeftDirectionX") || frame.ContainsKey("EyeRightDirectionX")) &&
            !result.ContainsKey("EyeLeftDirectionX") && !result.ContainsKey("EyeRightDirectionX"))
        {
            foreach (string eye in new[] { "EyeLeft", "EyeRight" })
            {
                result.Remove(eye + "X");
                result.Remove(eye + "Y");
            }
            foreach (var lane in _angles) lane.Value = null;
        }
        return result;
    }

    private Vector3 Filter(Lane lane, Vector3 current, int amount, long now, bool unit)
    {
        double elapsed = lane.Value.HasValue ? _time.GetElapsedTime(lane.Timestamp, now).TotalSeconds : 0;
        Vector3 filtered = current;
        if (lane.Value is Vector3 previous && elapsed > 0 && elapsed <= .25)
        {
            // Small tremors get the selected damping. Deliberate eye movements
            // shorten the time constant so the filter does not queue old frames.
            double distance = unit ? Math.Acos(Math.Clamp(Vector3.Dot(previous, current), -1, 1))
                : Vector3.Distance(previous, current);
            double tau = .12 * amount / 100d / (1 + 12 * distance);
            float alpha = (float)(1 - Math.Exp(-elapsed / tau));
            filtered = Vector3.Lerp(previous, current, alpha);
            if (unit) filtered = Unit(filtered) ?? current;
            // Very large finite historical angle values must not overflow state.
            if (!float.IsFinite(filtered.X) || !float.IsFinite(filtered.Y) || !float.IsFinite(filtered.Z))
                filtered = current;
        }
        lane.Value = filtered;
        lane.Timestamp = now;
        return filtered;
    }

    private static bool Finite(IReadOnlyDictionary<string, float> values, string key, out float value) =>
        values.TryGetValue(key, out value) && float.IsFinite(value);

    private static Vector3? Unit(Vector3 value)
    {
        float largest = MathF.Max(MathF.Abs(value.X), MathF.Max(MathF.Abs(value.Y), MathF.Abs(value.Z)));
        return largest > 0 && float.IsFinite(largest) ? Vector3.Normalize(value / largest) : null;
    }
}
