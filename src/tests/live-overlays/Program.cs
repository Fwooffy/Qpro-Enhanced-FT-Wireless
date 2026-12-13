using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qpro.GazeBridge;
using VRCFaceTracking;
using VRCFaceTracking.Core.Library;
using VRCFaceTracking.Core.Params.Expressions;

int checks = 0;
try
{
    RunChecks();
    Console.WriteLine($"PASS: {checks} live-overlay checks against the production module and referenced VRCFT API.");
}
catch (Exception error)
{
    Console.Error.WriteLine($"FAIL after {checks} checks: {error}");
    Environment.ExitCode = 1;
}

void RunChecks()
{
    using (var f = new Fixture())
    {
        f.ConfigureBrows(enabled: false, sensitivity: 1);
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true, jaw: .42f, lips: .25f);
        f.NativeWeight(0, float.NaN);
        f.NativeWeight(8, float.NaN);
        f.NativeWeight(9, float.PositiveInfinity);
        f.NativeWeight(10, float.NegativeInfinity);
        f.NativeWeight(11, float.MaxValue);
        f.NativeWeight(12, float.NaN);
        f.NativeWeight(13, float.MaxValue);
        f.NativeWeight(28, float.NegativeInfinity);
        f.NativeWeight(29, -float.MaxValue);
        f.NativeWeight(32, float.NaN);
        f.NativeWeight(33, float.PositiveInfinity);
        f.NativeWeight(61, -float.MaxValue); // Fractional-power lip-suck suppressor.
        f.NativeWeight(62, float.MaxValue);
        f.NativeWeight(63, float.PositiveInfinity);
        f.NativeWeight(68, float.NaN);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.MouthRaiserLower), 0, "nonfinite native MMF weight is neutralized before mapping");
        Near(Tongue(UnifiedExpressions.MouthRaiserUpper), 0, "positive infinity native weight is neutralized");
        Near(Tongue(UnifiedExpressions.MouthDimpleLeft), 0, "negative infinity native weight is neutralized");
        Near(Tongue(UnifiedExpressions.MouthDimpleRight), 1, "finite native weight is clamped to its supported range");
        Near(UnifiedTracking.Data.Eye.Left.Openness, 1, "nonfinite native blink cannot poison openness");
        Near(UnifiedTracking.Data.Eye.Right.Openness, 0, "extreme native blink is bounded before multiplication");
        Near(Tongue(UnifiedExpressions.BrowLowererLeft), 0, "nonfinite native brow remains neutral");
        Near(Tongue(UnifiedExpressions.MouthCornerPullLeft), 0, "nonfinite native smile cannot poison history");
        Near(Tongue(UnifiedExpressions.LipSuckUpperLeft), .25f, "negative suppressor cannot poison fractional lip-suck math");
        Near(Tongue(UnifiedExpressions.LipSuckUpperRight), 0, "large suppressor is bounded before lip-suck math");
        Near(Tongue(UnifiedExpressions.JawOpen), .42f, "valid native jaw survives neighboring malformed weights");
        f.Time += 10;
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true, jaw: .63f, lips: .36f);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), .63f, "healthy MMF frame resumes its exact jaw value");
        Near(Tongue(UnifiedExpressions.MouthRaiserLower), 0, "healthy frame stays finite after malformed input");
        Near(Tongue(UnifiedExpressions.LipPuckerUpperLeft), .36f, "healthy lip values remain unchanged");
        Near(UnifiedTracking.Data.Eye.Left.Openness, 1, "healthy native openness recovers");
    }

    using (var f = new Fixture())
    {
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true, jaw: .42f);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), .42f, "named producer supplies native jaw");
        f.Time += 60_000;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), .42f, "unchanged pose stays live while its named producer exists");
        f.LoseMap(); // Dispose only producer handles, without touching the consumer.
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "stopped named producer releases its native jaw output");
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true, jaw: .71f);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), .71f, "replacement producer with the same name is observed");
    }

    foreach (bool steamLink in new[] { false, true })
    {
        using var f = new Fixture(steamLink);
        f.SetBackupSession(active: true);
        void Native(float jaw, byte flags = 1) => f.Native(faceFlags: flags, eyeFollowing: true, eyesValid: true,
            lips: .25f, jaw: jaw, closure: .8f);
        void Verify(float closure, float jaw, string context)
        {
            Near(Tongue(UnifiedExpressions.MouthClosed), closure, context + ": mouth closure");
            Near(Tongue(UnifiedExpressions.JawOpen), jaw, context + ": native jaw remains live");
            Near(Tongue(UnifiedExpressions.LipPuckerUpperLeft), .25f, context + ": native pucker left");
            Near(Tongue(UnifiedExpressions.LipPuckerLowerRight), .25f, context + ": native pucker right");
            Near(Tongue(UnifiedExpressions.LipFunnelUpperLeft), .25f, context + ": native funnel");
            Near(Tongue(UnifiedExpressions.MouthPressLeft), .25f, context + ": native lip press");
        }
        Native(.5f);
        f.Module.Update();
        Verify(.8f, .5f, "native mouth before camera tongue");
        f.SendTongue(extension: .6f);
        f.Module.Update();
        Verify(.8f, .5f, "legacy bit0-only packet preserves native closure and jaw");
        Near(Tongue(UnifiedExpressions.TongueOut), .6f, "legacy camera packet still provides tongue output");
        f.SendTongue(extension: .6f, mouthEvidence: true);
        f.Module.Update();
        Verify(0, .5f, "genuine camera extension with an open jaw");
        f.SendTongue(extension: .6f);
        f.Module.Update();
        Verify(.8f, .5f, "a legacy packet clears earlier qualified mouth evidence");
        f.SendTongue(extension: .6f, mouthEvidence: true);
        f.Module.Update();
        Verify(0, .5f, "qualified mouth evidence resumes closure correction");
        Native(.35f);
        f.Module.Update();
        Verify(0, .35f, "jaw changes while camera tongue remains visible");
        Native(.04f);
        f.Module.Update();
        Verify(.8f, .04f, "closed-jaw pucker retains native closure");
        Native(.5f);
        f.SendTongue(extension: .12f, mouthEvidence: true);
        f.Module.Update();
        Verify(.4f, .5f, "small genuine extension partially eases closure");
        Native(.16f);
        f.Module.Update();
        Verify(.6f, .16f, "partial native jaw opening gently eases closure");
        Native(.5f);
        f.SendTongue(extension: .02f, mouthEvidence: true);
        f.Module.Update();
        Verify(.8f, .5f, "tiny camera extension retains native closure");
        f.SendTongue(extension: 0, mouthEvidence: true);
        f.Module.Update();
        Verify(.8f, .5f, "zero camera extension retains native closure");
        f.SendTongue(extension: .6f, mouthEvidence: true);
        f.Module.Update();
        Verify(0, .5f, "accepted extension resumes closure correction");
        f.SendTongue(enabled: false, extension: .6f);
        f.Module.Update();
        Verify(.8f, .5f, "off packet immediately restores native closure");
        f.SendTongue(extension: .6f, mouthEvidence: true);
        f.Module.Update();
        Verify(0, .5f, "camera closure correction before expiry");
        f.Time += 301;
        Native(.5f);
        f.Module.Update();
        Verify(.8f, .5f, "expired camera packet restores current native closure");
        f.SendTongue(extension: .6f);
        Native(.5f, flags: 0);
        UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.MouthClosed].Weight = .63f;
        UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.JawOpen].Weight = 0;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.MouthClosed), .63f, "fresh camera tongue cannot manufacture native mouth closure without lower-face input");
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "fresh camera tongue cannot manufacture an open jaw without lower-face input");
        Near(Tongue(UnifiedExpressions.TongueOut), .6f, "camera tongue remains independent of native lower-face availability");

        Native(.46f);
        f.SendTongue(extension: .6f);
        f.Module.Update();
        Verify(.8f, .46f, "native jaw before brief dropout");
        f.Time += 40;
        Native(.46f, flags: 0);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), .46f, "40ms dropout keeps the last observed native jaw");
        Near(Tongue(UnifiedExpressions.TongueOut), .6f, "jaw continuity keeps fresh camera tongue independent");
        Near(Tongue(UnifiedExpressions.LipPuckerUpperLeft), 0, "jaw continuity does not hold stale native lips");
        f.Time += 41;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "jaw continuity releases its own value after81ms");
        UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.JawOpen].Weight = .77f;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), .77f, "jaw expiry releases only once and preserves a subsequent provider");
        Native(.29f);
        f.Module.Update();
        Verify(.8f, .29f, "native rebound immediately replaces the old jaw sample");
        f.Time += 40;
        Native(.29f, flags: 0);
        UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.JawOpen].Weight = .73f;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), .73f, "jaw bridge does not rewrite another provider's newer sample");
        f.Time += 41;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), .73f, "jaw expiry preserves the newer provider's sample via compare-exchange");

        Native(.38f);
        f.SendTongue(extension: .6f);
        f.Module.Update();
        f.Time += 20;
        Native(.38f, flags: 0);
        f.SendTongue(enabled: false, extension: .6f);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "explicit Off releases jaw continuity immediately");
        f.SendTongue(extension: .6f);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "re-enabling without native data cannot resurrect an old jaw");
        Native(.33f);
        f.Module.Update();
        f.Time += 20;
        Native(.33f, flags: 0);
        f.SendTongue(enabled: false, extension: .6f);
        f.SendTongue(extension: .6f);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "queued Off then On packets reset the previous native jaw observation");
        Native(.04f);
        f.Module.Update();
        f.Time += 20;
        Native(.04f, flags: 0);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "a closed native jaw cannot seed an open continuity hold");

        Native(.41f);
        f.Module.Update();
        f.Module.Status = ModuleState.Idle;
        f.Module.Update();
        f.Time += 20;
        Native(.41f, flags: 0);
        UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.JawOpen].Weight = .68f;
        f.Module.Status = ModuleState.Active;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), .68f, "inactive lifecycle discards jaw ownership before reacquisition");

        Native(.47f);
        f.SendTongue(extension: 0);
        f.Module.Update();
        Verify(.8f, .47f, "open native jaw while active camera tongue is hidden");
        f.Time += 20;
        Native(.47f, flags: 0);
        f.SendTongue(extension: .6f);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), .47f, "native dropout exactly at tongue onset keeps the just-observed jaw");
        f.Time += 60;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), .47f, "onset bridge retains the existing 80ms observation window");
        f.Time++;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "tongue onset cannot extend the native observation lifetime");

        f.SendTongue(enabled: false, extension: 0);
        Native(.49f);
        f.Module.Update();
        Verify(.8f, .49f, "native jaw while camera session is off");
        f.Time += 20;
        Native(.49f, flags: 0);
        f.SendTongue(extension: .6f);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "a first camera packet cannot reuse native-only jaw history");

        Native(.52f);
        f.SendTongue(extension: 0);
        f.Module.Update();
        f.Time += 10;
        Native(.02f);
        f.SendTongue(extension: .6f);
        f.Module.Update();
        Verify(.8f, .02f, "real native closure at tongue onset wins immediately");
        f.Time += 10;
        Native(.02f, flags: 0);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "onset closure clears the earlier open observation");

        Native(.44f);
        f.SendTongue(extension: 0);
        f.Module.Update();
        f.Time += 20;
        Native(.44f, flags: 0);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "hidden tongue cannot bridge ordinary native loss");
        f.SendTongue(extension: .6f);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "later extension cannot resurrect a jaw after hidden native loss");

        Native(.45f);
        f.SendTongue(extension: 0);
        f.Module.Update();
        f.Time += 20;
        Native(.45f, flags: 0);
        f.SendTongue(enabled: false, extension: 0);
        f.SendTongue(extension: .6f);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.JawOpen), 0, "Off/On clears a jaw cached while camera tongue was hidden");

        Native(.51f);
        f.SendTongue(extension: .6f);
        f.Module.Update();
        f.Time += 40;
        Native(.51f, flags: 0);
        UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.JawOpen].Weight = .71f;
        Task.WhenAll(Task.Run(() => f.Module.Update()), Task.Run(() => f.Module.Teardown())).GetAwaiter().GetResult();
        Near(Tongue(UnifiedExpressions.JawOpen), .71f, "concurrent Update/Teardown preserves replacement-provider jaw ownership");
    }
    var brows = new[] { UnifiedExpressions.BrowPinchLeft, UnifiedExpressions.BrowLowererLeft,
        UnifiedExpressions.BrowPinchRight, UnifiedExpressions.BrowLowererRight, UnifiedExpressions.BrowInnerUpLeft,
        UnifiedExpressions.BrowInnerUpRight, UnifiedExpressions.BrowOuterUpLeft, UnifiedExpressions.BrowOuterUpRight };
    foreach (bool steamLink in new[] { false, true })
    foreach (bool sourceLost in new[] { false, true })
    {
        using var f = new Fixture(steamLink);
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true, lips: .4f);
        f.Module.Update();
        var lipShapes = new[]
        {
            UnifiedExpressions.MouthPressLeft, UnifiedExpressions.MouthPressRight,
            UnifiedExpressions.LipPuckerUpperLeft, UnifiedExpressions.LipPuckerLowerRight,
            UnifiedExpressions.LipFunnelUpperLeft, UnifiedExpressions.LipFunnelLowerRight,
            UnifiedExpressions.LipSuckUpperLeft, UnifiedExpressions.LipSuckLowerRight,
            UnifiedExpressions.MouthUpperLeft, UnifiedExpressions.MouthLowerRight
        };
        float Expected(UnifiedExpressions shape, float sample) => steamLink && shape == UnifiedExpressions.LipSuckUpperLeft
            ? Math.Min(1 - MathF.Pow(sample, 1f / 6), sample) : sample;
        foreach (var shape in lipShapes) Near(Tongue(shape), Expected(shape, .4f), "native lip samples reach their existing mapped channels");
        UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.MouthPressLeft].Weight = .83f;
        if (sourceLost)
        {
            if (steamLink) f.Time += 501;
            else f.LoseMap();
        }
        else f.Native(faceFlags: 0, eyeFollowing: true, eyesValid: true, lips: .9f);
        f.Module.Update();
        foreach (var shape in lipShapes.Skip(1)) Near(Tongue(shape), 0, "unavailable native lower face releases previously mapped lip shapes");
        Near(Tongue(UnifiedExpressions.MouthPressLeft), .83f, "native lip release preserves a replacement provider's value");
        UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.LipFunnelUpperLeft].Weight = .72f;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.LipFunnelUpperLeft), .72f, "an already released lip is not repeatedly reset");
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true, lips: .2f);
        f.Module.Update();
        foreach (var shape in lipShapes) Near(Tongue(shape), Expected(shape, .2f), "native lower-face recovery resumes the current lip sample");
        f.Module.Status = ModuleState.Idle;
        f.Module.Update();
        UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.LipFunnelUpperLeft].Weight = .69f;
        f.Module.Status = ModuleState.Active;
        f.Native(faceFlags: 0, eyeFollowing: true, eyesValid: true);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.LipFunnelUpperLeft), .69f, "reactivating without a lower face does not clear a new owner's lip");
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true, lips: .3f);
        f.Module.Update();
        f.SetSlotOwnership(eyes: true, mouth: false);
        UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.LipFunnelUpperLeft].Weight = .61f;
        f.Native(faceFlags: 0, eyeFollowing: true, eyesValid: true);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.LipFunnelUpperLeft), .61f, "revoking the expression slot discards lip ownership before source loss");
        f.SetSlotOwnership(eyes: true, mouth: true);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.LipFunnelUpperLeft), .61f, "reacquiring the expression slot without input preserves its new owner's lip");
    }
    foreach (bool steamLink in new[] { false, true })
    foreach (bool mapLost in new[] { false, true })
    foreach (bool eyeSlot in new[] { false, true })
    {
        using var f = new Fixture(steamLink);
        f.SetSlotOwnership(eyes: eyeSlot, mouth: !eyeSlot);
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true, brow: .3f);
        f.Module.Update();
        foreach (var shape in brows) Near(Tongue(shape), .3f, "a valid upper face supplies native brows for either slot");
        f.ConfigureBrows(enabled: true, sensitivity: 2);
        f.Module.Update();
        foreach (var shape in brows) Near(Tongue(shape), .6f, "active brow sensitivity scales each brow channel");
        f.ConfigureBrows(enabled: false, sensitivity: 3);
        f.Module.Update();
        foreach (var shape in brows) Near(Tongue(shape), .3f, "disabled brow adjustment retains native weights");
        f.ConfigureBrows(enabled: true, sensitivity: .5f);
        f.Module.Update();
        foreach (var shape in brows) Near(Tongue(shape), .15f, "lower brow sensitivity reduces each channel");
        f.SetBackupSession(active: false);
        f.Module.Update();
        foreach (var shape in brows) Near(Tongue(shape), .3f, "stopped backup adjustments preserve native brows");
        f.SetBackupSession(active: true);
        f.Module.Update();
        foreach (var shape in brows) Near(Tongue(shape), .15f, "active backup applies the saved brow sensitivity");
        f.ConfigureBrows(enabled: false, sensitivity: 1);
        f.Module.Update();
        // A second provider can supply a different value for one of the shapes.
        UnifiedTracking.Data.Shapes[(int)brows[0]].Weight = .7f;
        if (mapLost)
        {
            if (steamLink) f.Time += 501;
            else f.LoseMap();
        }
        else f.Native(faceFlags: 1, eyeFollowing: false, eyesValid: true, brow: .9f);
        f.Module.Update();
        foreach (var shape in brows.Skip(1)) Near(Tongue(shape), 0, "upper source loss clears each previously written brow");
        Near(Tongue(brows[0]), .7f, "source loss preserves another provider's current brow");
        if (!mapLost && !eyeSlot) Near(Tongue(UnifiedExpressions.TongueOut), .85f, "upper face loss preserves available lower-face tracking");
        UnifiedTracking.Data.Shapes[(int)brows[1]].Weight = .6f;
        f.Module.Update();
        Near(Tongue(brows[1]), .6f, "an already released brow is not repeatedly neutralized");
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true, brow: .2f);
        f.Module.Update();
        Near(Tongue(brows[1]), .2f, "upper face recovery resumes native brow output");
        f.Module.Status = ModuleState.Idle;
        f.Module.Update();
        f.Module.Status = ModuleState.Active;
        f.Native(faceFlags: 1, eyeFollowing: false, eyesValid: true);
        f.Module.Update();
        Near(Tongue(brows[1]), .2f, "reactivation with no sample does not clear a previous owner's brow");
    }
    foreach (string nativeStyle in new[] { "Off", "Strong" })
    {
        foreach ((float left, float right, float strongLeft, float strongRight) in new[]
        { (.72f, .03f, 1f, 0f), (.03f, .72f, 0f, 1f), (.75f, .75f, 1f, 1f) })
        {
            using var f = new Fixture();
            f.ConfigureCheekStyle(nativeStyle);
            f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true,
                leftCheek: left, rightCheek: right);
            f.Module.Update();
            // Allow the native 1/0 two-sided confirmation to complete without
            // sleeping or relying on the installed Hub's session/preferences.
            f.Time += 60;
            f.Module.Update();
            Near(Tongue(UnifiedExpressions.CheekPuffLeft), nativeStyle == "Off" ? left : strongLeft,
                $"native left cheek follows {nativeStyle}");
            Near(Tongue(UnifiedExpressions.CheekPuffRight), nativeStyle == "Off" ? right : strongRight,
                $"native right cheek follows {nativeStyle}");
            Near(Tongue(UnifiedExpressions.TongueOut), .85f, "native cheek adjustment leaves the tongue source active");
            f.SetCheekSession(active: false);
            f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true, leftCheek: .42f, rightCheek: .23f);
            f.Module.Update();
            Near(Tongue(UnifiedExpressions.CheekPuffLeft), .42f, "stopped Hub session restores exact native left cheek");
            Near(Tongue(UnifiedExpressions.CheekPuffRight), .23f, "stopped Hub session restores exact native right cheek");
        }
    }

    foreach (bool missingMap in new[] { false, true })
    {
        using var f = new Fixture();
        f.ConfigureCheekStyle("Off");
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true, leftCheek: .75f, rightCheek: .1f);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.CheekPuffLeft), .75f, "native left cheek reaches production output");
        Near(Tongue(UnifiedExpressions.CheekPuffRight), .1f, "native right cheek reaches production output");
        if (missingMap) f.LoseMap();
        else f.Native(faceFlags: 0, eyeFollowing: true, eyesValid: false);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.CheekPuffLeft), 0f, "source loss releases previously owned left native cheek");
        Near(Tongue(UnifiedExpressions.CheekPuffRight), 0f, "source loss releases previously owned right native cheek");
        UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.CheekPuffLeft].Weight = .37f;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.CheekPuffLeft), .37f, "released native cheek slot is not repeatedly overwritten");
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true, leftCheek: .4f, rightCheek: .6f);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.CheekPuffLeft), .4f, "native left cheek recovers after source loss");
        Near(Tongue(UnifiedExpressions.CheekPuffRight), .6f, "native right cheek recovers after source loss");
    }

    // Named test maps and ephemeral loopback ports keep these checks separate
    // from an installed module, Virtual Desktop, or a connected headset.
    using (var f = new Fixture())
    {
        f.Native(faceFlags: 3, eyeFollowing: false, eyesValid: true);
        f.Module.Update();
        Near(UnifiedTracking.Data.Eye.Left.Gaze.x, .2f, "native left ray preserved");
        Near(UnifiedTracking.Data.Eye.Right.Gaze.x, -.3f, "native right ray stays independent");
        Near(Tongue(UnifiedExpressions.TongueOut), .25f, "VD alternate tongue layout uses FaceFlags byte zero");
        Near(Tongue(UnifiedExpressions.TongueLeft), .4f, "alternate layout keeps native tongue direction");
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.TongueOut), .85f, "VD standard tongue layout stays native");
        Near(Tongue(UnifiedExpressions.TongueLeft), 0f, "standard layout clears previous direction");
    }

    foreach (bool missingMap in new[] { false, true })
    {
        using var f = new Fixture();
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true);
        f.SendAll();
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.TongueOut), .7f, "fresh camera tongue applies");
        Near(UnifiedTracking.Data.Eye.Left.Gaze.x, .65f, "fresh left custom gaze applies");
        Near(UnifiedTracking.Data.Eye.Right.Gaze.x, -.55f, "fresh right custom gaze applies");
        Near(UnifiedTracking.Data.Eye.Left.PupilDiameter_MM, 6.2f, "fresh pupil applies");
        if (missingMap) f.LoseMap();
        else f.Native(faceFlags: 0, eyeFollowing: true, eyesValid: false);
        f.Time += 351;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.TongueOut), 0f, $"expired tongue clears with missingMap={missingMap}");
        Near(Tongue(UnifiedExpressions.TongueRoll), 0f, "expired tongue clears camera-only shapes");
        Near(UnifiedTracking.Data.Eye.Left.Gaze.x, 0f, "expired left overlay clears without native gaze");
        Near(UnifiedTracking.Data.Eye.Right.Gaze.x, 0f, "expired right overlay clears without native gaze");
        Near(UnifiedTracking.Data.Eye.Left.PupilDiameter_MM, 5f, "expired pupil returns to neutral");
        if (missingMap)
        {
            SetSentinels();
            f.Module.Update();
            CheckSentinels("already released overlays do not repeatedly overwrite slots");
        }
        f.Native(faceFlags: 3, eyeFollowing: false, eyesValid: true);
        f.Module.Update();
        Near(UnifiedTracking.Data.Eye.Left.Gaze.x, .2f, "native gaze recovers after source loss");
        Near(Tongue(UnifiedExpressions.TongueOut), .25f, "native tongue recovers after source loss");
    }

    foreach (bool missingMap in new[] { false, true })
    {
        using var f = new Fixture();
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true);
        f.SendAll();
        f.Module.Update();
        if (missingMap) f.LoseMap();
        else f.Native(faceFlags: 0, eyeFollowing: true, eyesValid: false);
        f.SendAll(enabled: false);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.TongueOut), 0f, "disabled tongue clears immediately without source");
        Near(UnifiedTracking.Data.Eye.Left.Gaze.x, 0f, "disabled gaze clears immediately without source");
        Near(UnifiedTracking.Data.Eye.Left.PupilDiameter_MM, 5f, "disabled pupil clears immediately without source");
    }

    using (var f = new Fixture())
    {
        f.Native(faceFlags: 3, eyeFollowing: true, eyesValid: true);
        f.SendAll();
        f.Module.Update();
        f.SendAll(enabled: false);
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.TongueOut), .25f, "stop packet selects valid native tongue immediately");
        Near(UnifiedTracking.Data.Eye.Left.Gaze.x, .2f, "stop packet selects exact native left gaze");
        Near(UnifiedTracking.Data.Eye.Right.Gaze.x, -.3f, "stop packet selects exact native right gaze");
        f.SendAll();
        f.Module.Update();
        f.Time += 351;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.TongueOut), .25f, "expiry selects valid native tongue");
        Near(UnifiedTracking.Data.Eye.Left.Gaze.x, .2f, "expiry selects valid native gaze");
    }

    using (var f = new Fixture())
    {
        f.Native(faceFlags: 1, eyeFollowing: true, eyesValid: true);
        f.SendGaze(.65f, .1f, float.NaN, float.PositiveInfinity);
        f.Module.Update();
        Near(UnifiedTracking.Data.Eye.Left.Gaze.x, .65f, "finite left packet remains independent");
        Near(UnifiedTracking.Data.Eye.Right.Gaze.x, -.3f, "nonfinite right packet uses native right eye");
        f.SendGaze(float.NaN, .1f, -.55f, -.1f);
        f.Module.Update();
        Near(UnifiedTracking.Data.Eye.Left.Gaze.x, .2f, "nonfinite left packet returns to native left eye");
        Near(UnifiedTracking.Data.Eye.Right.Gaze.x, -.55f, "finite right packet remains valid");
        f.Native(faceFlags: 0, eyeFollowing: false, eyesValid: false);
        f.SendTongue(valid: false);
        f.Module.Update();
        Check(float.IsFinite(Tongue(UnifiedExpressions.TongueOut)), "nonfinite tongue packet never writes NaN");
    }

    using (var f = new Fixture())
    {
        f.LoseMap();
        SetSentinels();
        f.Module.Update();
        CheckSentinels("a module without an applied overlay leaves unowned slots untouched");
        f.SetSlotOwnership(eyes: false, mouth: false);
        f.SendAll();
        f.Module.Update();
        f.Time += 500;
        f.Module.Update();
        CheckSentinels("unavailable VRCFT eye and expression slots are never written");
    }

    using (var f = new Fixture())
    {
        f.Native(faceFlags: 3, eyeFollowing: true, eyesValid: true);
        f.Module.Status = ModuleState.Idle;
        SetSentinels();
        f.SendAll();
        f.Module.Update();
        CheckSentinels("inactive module leaves other module output untouched");
        f.SendAll(); // Queued after the inactive Update: must be discarded on resume.
        f.Module.Status = ModuleState.Active;
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.TongueOut), .25f, "queued inactive tongue cannot become fresh on resume");
        Near(UnifiedTracking.Data.Eye.Left.Gaze.x, .2f, "queued inactive gaze cannot become fresh on resume");
        f.SendAll();
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.TongueOut), .7f, "new active packet may acquire tongue ownership");
    }

    using (var f = new Fixture())
    {
        f.Native(faceFlags: 3, eyeFollowing: true, eyesValid: true);
        f.SendMalformedThenValid();
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.TongueOut), .7f, "short and empty datagrams do not block valid tongue");
        Near(UnifiedTracking.Data.Eye.Left.Gaze.x, .65f, "short and empty datagrams do not block valid gaze");
        Near(UnifiedTracking.Data.Eye.Left.PupilDiameter_MM, 6.2f, "short and empty datagrams do not block valid pupil");
    }

    using (var f = new Fixture())
    {
        f.Native(faceFlags: 3, eyeFollowing: true, eyesValid: true);
        f.Module.Status = ModuleState.Idle;
        f.Module.Update();
        for (int i = 0; i < 300; i++) f.SendTongue();
        f.Module.Status = ModuleState.Active;
        f.Module.Update();
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.TongueOut), .25f, "a multi-update drain never replays the remainder as fresh");
        f.SendTongue();
        f.Module.Update();
        Near(Tongue(UnifiedExpressions.TongueOut), .7f, "active packets work after a long queued backlog drains");
    }
}

float Tongue(UnifiedExpressions expression) => UnifiedTracking.Data.Shapes[(int)expression].Weight;
void Near(float actual, float expected, string label) =>
    Check(float.IsFinite(actual) && Math.Abs(actual - expected) < .0001f, $"{label}: expected {expected}, got {actual}");
void Check(bool ok, string label)
{
    checks++;
    if (!ok) throw new InvalidOperationException(label);
}
void SetSentinels()
{
    UnifiedTracking.Data.Eye.Left.Gaze.x = .123f;
    UnifiedTracking.Data.Eye.Right.Gaze.x = .234f;
    UnifiedTracking.Data.Eye.Left.PupilDiameter_MM = 4.321f;
    UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.TongueOut].Weight = .345f;
    UnifiedTracking.Data.Shapes[(int)UnifiedExpressions.BrowOuterUpRight].Weight = .456f;
}
void CheckSentinels(string label)
{
    Near(UnifiedTracking.Data.Eye.Left.Gaze.x, .123f, label + ": left gaze");
    Near(UnifiedTracking.Data.Eye.Right.Gaze.x, .234f, label + ": right gaze");
    Near(UnifiedTracking.Data.Eye.Left.PupilDiameter_MM, 4.321f, label + ": pupil");
    Near(Tongue(UnifiedExpressions.TongueOut), .345f, label + ": tongue");
    Near(Tongue(UnifiedExpressions.BrowOuterUpRight), .456f, label + ": brow");
}

sealed class Fixture : IDisposable
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private readonly UdpClient _sender = new(AddressFamily.InterNetwork);
    private readonly UdpClient _gaze = Socket();
    private readonly UdpClient _tongue = Socket();
    private readonly UdpClient _pupil = Socket();
    private MemoryMappedFile? _map;
    private MemoryMappedViewAccessor? _view;
    private readonly string _mapName = "QproOverlayTest." + Guid.NewGuid().ToString("N");
    private readonly ParsePacket? _steamParser;
    internal long Time = 1000;
    internal TrackingModule Module { get; }

    internal Fixture(bool steamLink = false)
    {
        if (steamLink) Time = Environment.TickCount64;
        Module = (TrackingModule)Activator.CreateInstance(typeof(TrackingModule), Private,
            binder: null, args: [new Func<long>(() => Time), _mapName], culture: null)!;
        for (Type? type = Module.GetType(); type is not null; type = type.BaseType)
        {
            foreach (FieldInfo field in type.GetFields(Private | BindingFlags.Public | BindingFlags.DeclaredOnly))
                if (typeof(ILogger).IsAssignableFrom(field.FieldType)) field.SetValue(Module, NullLogger.Instance);
            foreach (PropertyInfo property in type.GetProperties(Private | BindingFlags.Public | BindingFlags.DeclaredOnly))
                if (property.CanWrite && typeof(ILogger).IsAssignableFrom(property.PropertyType))
                    property.SetValue(Module, NullLogger.Instance);
        }
        Set("_gazeSocket", _gaze); Set("_tongueSocket", _tongue); Set("_pupilSocket", _pupil);
        SetCheekSession(active: true);
        ConfigureCheekStyle("Off");
        Set("_nextCheekSuckModeCheckTick", long.MaxValue);
        Set("_nextEyebrowSettingsCheckTick", long.MaxValue);
        Set("_wasActive", true);
        Set("_useSteamLink", steamLink);
        if (steamLink)
        {
            Type sourceType = typeof(TrackingModule).Assembly.GetType("Qpro.GazeBridge.SteamOscSource")!;
            object source = Activator.CreateInstance(sourceType, Private, binder: null, args: [0], culture: null)!;
            Set("_steamSource", source);
            _steamParser = sourceType.GetMethod("ParseDatagram", Private)!.CreateDelegate<ParsePacket>(source);
        }
        SetSlotOwnership(eyes: true, mouth: true);
        Module.Status = ModuleState.Active;
        // Drain tests use a larger receiver buffer to preserve their complete backlog.
        _tongue.Client.ReceiveBufferSize = 1024 * 1024;
    }

    internal void SetSlotOwnership(bool eyes, bool mouth)
    {
        Set("_needsEye", eyes); Set("_needsExpression", mouth);
    }

    internal void ConfigureCheekStyle(string style)
    {
        Assembly assembly = typeof(TrackingModule).Assembly;
        Type mode = assembly.GetType("Qpro.GazeBridge.CheekPuffMode")!;
        Set("_cheekPuffMode", Enum.Parse(mode, style));
        // Keep an offline fixture from reading or changing the user's saved
        // Hub preferences while exercising each native mapping style.
        Set("_nextCheekPuffModeCheckTick", long.MaxValue);
    }

    internal void SetCheekSession(bool active)
    {
        Set("_cheekSessionActive", active);
        Set("_nextCheekSessionCheckTick", long.MaxValue);
    }

    internal void SetBackupSession(bool active)
    {
        Set("_companionBackup", true);
        SetCheekSession(active);
    }

    internal void ConfigureBrows(bool enabled, float sensitivity)
    {
        Type settings = typeof(TrackingModule).Assembly.GetType("Qpro.Shared.EyebrowSettings")!;
        Set("_eyebrowSettings", Activator.CreateInstance(settings, enabled, sensitivity));
        Set("_nextEyebrowSettingsCheckTick", long.MaxValue);
    }

    internal void Native(byte faceFlags, bool eyeFollowing, bool eyesValid,
        float leftCheek = 0f, float rightCheek = 0f, float brow = 0f, float lips = 0f, float jaw = 0f, float closure = 0f)
    {
        if (_steamParser is not null)
        {
            foreach (string name in new[] { "BrowLowererL", "BrowLowererR", "InnerBrowRaiserL", "InnerBrowRaiserR", "OuterBrowRaiserL", "OuterBrowRaiserR" })
                SteamValue("/sl/xrfb/facew/" + name, brow);
            foreach (string name in new[] { "LipPressorL", "LipPressorR", "LipPuckerL", "LipPuckerR", "LipFunnelerLt", "LipFunnelerLb", "LipFunnelerRt", "LipFunnelerRb", "LipSuckLt", "LipSuckLb", "LipSuckRt", "LipSuckRb", "MouthLeft", "MouthRight" })
                SteamValue("/sl/xrfb/facew/" + name, lips);
            SteamValue("/sl/xrfb/facew/JawDrop", jaw);
            SteamValue("/sl/xrfb/facew/LipsToward", closure);
            SteamValue("/sl/xrfb/facew/TongueOut", .85f);
            SteamValue("/sl/xrfb/facec/UpperFace", eyeFollowing ? 1 : 0);
            SteamValue("/sl/xrfb/facec/LowerFace", (faceFlags & 1) != 0 ? 1 : 0);
            return;
        }
        if (_view is null)
        {
            _map = MemoryMappedFile.CreateNew(_mapName, 360);
            _view = _map.CreateViewAccessor();
        }
        byte[] state = new byte[360];
        state[0] = faceFlags;
        state[1] = (byte)(eyeFollowing ? 1 : 0);
        state[292] = state[293] = (byte)(eyesValid ? 1 : 0);
        foreach (int index in new[] { 0, 1, 22, 23, 57, 58 }) WriteFloat(state, 4 + index * 4, brow);
        foreach (int index in new[] { 34, 35, 36, 37, 38, 39, 40, 41, 44, 45, 46, 47, 53, 54 }) WriteFloat(state, 4 + index * 4, lips);
        WriteFloat(state, 4 + 24 * 4, jaw);
        WriteFloat(state, 4 + 50 * 4, closure);
        WriteFloat(state, 4 + 2 * 4, leftCheek);
        WriteFloat(state, 4 + 3 * 4, rightCheek);
        WriteFloat(state, 4 + 63 * 4, .25f);
        WriteFloat(state, 4 + 64 * 4, .4f);
        WriteFloat(state, 4 + 68 * 4, .85f);
        WriteFloat(state, 296 + 4, -MathF.Sin(.1f));
        WriteFloat(state, 296 + 12, MathF.Cos(.1f));
        WriteFloat(state, 324 + 4, MathF.Sin(.15f));
        WriteFloat(state, 324 + 12, MathF.Cos(.15f));
        _view.WriteArray(0, state, 0, state.Length);
    }

    internal void LoseMap()
    {
        _view?.Dispose(); _map?.Dispose();
        _view = null; _map = null;
    }

    internal void NativeWeight(int index, float value) => _view!.Write(4 + index * 4, value);

    private void SteamValue(string address, float value)
    {
        int padded = (address.Length + 4) & ~3;
        byte[] packet = new byte[padded + 8];
        Encoding.ASCII.GetBytes(address, packet);
        packet[padded] = (byte)',';
        packet[padded + 1] = (byte)'f';
        BinaryPrimitives.WriteSingleBigEndian(packet.AsSpan(padded + 4), value);
        if (!_steamParser!(packet, Time)) throw new InvalidOperationException("Synthetic Steam brow packet was rejected.");
    }

    private delegate bool ParsePacket(ReadOnlySpan<byte> packet, long tick);

    internal void SendAll(bool enabled = true)
    {
        SendGaze(.65f, .1f, -.55f, -.1f, enabled ? (byte)3 : (byte)0);
        SendTongue(enabled);
        SendPupil(enabled);
    }

    internal void SendGaze(float leftX, float leftY, float rightX, float rightY, byte flags = 3)
    {
        byte[] packet = Packet("QPGE", 24, flags);
        WriteFloat(packet, 8, leftX); WriteFloat(packet, 12, leftY);
        WriteFloat(packet, 16, rightX); WriteFloat(packet, 20, rightY);
        Send(_gaze, packet);
    }

    internal void SendTongue(bool enabled = true, bool valid = true, float extension = .7f, bool mouthEvidence = false)
    {
        byte[] packet = Packet("QPTO", 56, enabled ? (byte)(mouthEvidence ? 3 : 1) : (byte)0);
        for (int i = 0; i < 12; i++) WriteFloat(packet, 8 + i * 4, .7f);
        WriteFloat(packet, 8, extension);
        if (!valid) WriteFloat(packet, 8, float.NaN);
        Send(_tongue, packet);
    }

    internal void SendPupil(bool enabled = true)
    {
        byte[] packet = Packet("QPDI", 16, enabled ? (byte)3 : (byte)0);
        WriteFloat(packet, 8, 6.2f); WriteFloat(packet, 12, 6.4f);
        Send(_pupil, packet);
    }

    internal void SendMalformedThenValid()
    {
        foreach (UdpClient target in new[] { _gaze, _tongue, _pupil })
        {
            Send(target, []);
            Send(target, [1]);
        }
        SendAll();
    }

    private void Send(UdpClient target, byte[] packet)
    {
        _sender.Send(packet, packet.Length, (IPEndPoint)target.Client.LocalEndPoint!);
        // This tests an already-delivered packet, not the scheduler delay
        // between a loopback Send and the receiver becoming readable.
        if (!target.Client.Poll(1_000_000, SelectMode.SelectRead))
            throw new IOException("The isolated loopback fixture packet did not arrive within one second.");
    }
    private void Set(string field, object? value) =>
        typeof(TrackingModule).GetField(field, Private)!.SetValue(Module, value);
    private static UdpClient Socket()
    {
        var result = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        result.Client.Blocking = false;
        return result;
    }
    private static byte[] Packet(string magic, int length, byte flags)
    {
        byte[] result = new byte[length];
        System.Text.Encoding.ASCII.GetBytes(magic).CopyTo(result, 0);
        result[4] = 1; result[5] = flags;
        return result;
    }
    private static void WriteFloat(byte[] bytes, int offset, float value) =>
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset, 4), BitConverter.SingleToInt32Bits(value));
    public void Dispose()
    {
        Module.Teardown();
        LoseMap();
        _sender.Dispose();
    }
}
