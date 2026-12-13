using VRCFaceTracking;
using VRCFaceTracking.Core.Params.Expressions;

namespace Qpro.GazeBridge;

// Native values stay unchanged while available. Remember only the lip and
// mouth-translation slots we wrote so source loss can release them once without
// erasing a newer value supplied by another VRCFT provider.
internal sealed class NativeLipOutputState
{
    private static readonly int[] Targets =
    [
        (int)UnifiedExpressions.LipSuckUpperLeft, (int)UnifiedExpressions.LipSuckUpperRight,
        (int)UnifiedExpressions.LipSuckLowerLeft, (int)UnifiedExpressions.LipSuckLowerRight,
        (int)UnifiedExpressions.LipFunnelUpperLeft, (int)UnifiedExpressions.LipFunnelUpperRight,
        (int)UnifiedExpressions.LipFunnelLowerLeft, (int)UnifiedExpressions.LipFunnelLowerRight,
        (int)UnifiedExpressions.LipPuckerUpperLeft, (int)UnifiedExpressions.LipPuckerUpperRight,
        (int)UnifiedExpressions.LipPuckerLowerLeft, (int)UnifiedExpressions.LipPuckerLowerRight,
        (int)UnifiedExpressions.MouthPressLeft, (int)UnifiedExpressions.MouthPressRight,
        (int)UnifiedExpressions.MouthTightenerLeft, (int)UnifiedExpressions.MouthTightenerRight,
        (int)UnifiedExpressions.MouthStretchLeft, (int)UnifiedExpressions.MouthStretchRight,
        (int)UnifiedExpressions.MouthClosed,
        (int)UnifiedExpressions.MouthLowerDownLeft, (int)UnifiedExpressions.MouthLowerDownRight,
        (int)UnifiedExpressions.MouthUpperLeft, (int)UnifiedExpressions.MouthUpperRight,
        (int)UnifiedExpressions.MouthLowerLeft, (int)UnifiedExpressions.MouthLowerRight,
        (int)UnifiedExpressions.MouthUpperUpLeft, (int)UnifiedExpressions.MouthUpperUpRight,
        (int)UnifiedExpressions.MouthUpperDeepenLeft, (int)UnifiedExpressions.MouthUpperDeepenRight
    ];
    private static readonly Dictionary<int, int> TargetIndices = Targets
        .Select((target, index) => (target, index)).ToDictionary(entry => entry.target, entry => entry.index);
    private readonly float[] _last = new float[Targets.Length];
    private bool _applied;

    internal static bool Contains(int target) => TargetIndices.ContainsKey(target);

    internal void Write(int target, float value)
    {
        // Remember the value we write, rather than sampling the shared output
        // afterward when another provider may already have replaced it.
        _last[TargetIndices[target]] = value;
        UnifiedTracking.Data.Shapes[target].Weight = value;
        _applied = true;
    }

    internal void Release()
    {
        if (!_applied) return;
        _applied = false;
        for (int i = 0; i < Targets.Length; i++)
            Interlocked.CompareExchange(ref UnifiedTracking.Data.Shapes[Targets[i]].Weight, 0, _last[i]);
    }

    internal void Reset() => _applied = false;
}
