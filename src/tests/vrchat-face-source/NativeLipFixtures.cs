using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Qpro.GazeBridge;
using QproFaceTracking.Hub;

internal static class NativeLipFixtures
{
    internal static int Run()
    {
        int checks = 0;
        foreach (bool steam in new[] { false, true })
        foreach (bool idle in new[] { false, true })
        {
            if (!steam && !OperatingSystem.IsWindows()) continue;
            long now = 1000;
            string mapName = "QproNativeLipFixture." + Guid.NewGuid();
            using var map = steam ? null : MemoryMappedFile.CreateNew(mapName, 360);
            using var view = map?.CreateViewAccessor();
            using var source = new VrchatFaceSource(steam, mapName, new(0, 0, 0, 0, null), () => now,
                loadPreferences: false, enableGaze: false, enableTongue: false, enablePupils: false, unadjustedNative: idle);
            source.SetFaceAdjustments(new(false, false, false, true, false, false));
            float[] weights = new float[70];
            for (int i = 34; i <= 54; i++) weights[i] = .01f + (i - 34) * .02f;
            (int Index, string[] Outputs)[] shapes =
            [
                (34, ["LipFunnelLowerLeft"]), (35, ["LipFunnelUpperLeft"]),
                (36, ["LipFunnelLowerRight"]), (37, ["LipFunnelUpperRight"]),
                (38, ["MouthPressLeft"]), (39, ["MouthPressRight"]),
                (40, ["LipPuckerUpperLeft", "LipPuckerLowerLeft"]), (41, ["LipPuckerUpperRight", "LipPuckerLowerRight"]),
                (42, ["MouthStretchLeft"]), (43, ["MouthStretchRight"]),
                (44, ["LipSuckLowerLeft"]), (46, ["LipSuckLowerRight"]),
                (48, ["MouthTightenerLeft"]), (49, ["MouthTightenerRight"]), (50, ["MouthClosed"]),
                (51, ["MouthLowerDownLeft"]), (52, ["MouthLowerDownRight"]),
                (53, ["MouthUpperLeft", "MouthLowerLeft"]), (54, ["MouthUpperRight", "MouthLowerRight"])
            ];
            Publish(available: true);
            var frame = source.Read();
            foreach (var shape in shapes)
            foreach (string output in shape.Outputs)
                Check(frame.TryGetValue(output, out float actual) && actual == weights[shape.Index],
                    $"{(steam ? "Steam" : "VD")} {(idle ? "idle" : "active")} changed native {output}.");
            float leftSuppressor = steam ? weights[53] : weights[61];
            float rightSuppressor = steam ? weights[54] : weights[62];
            Check(MathF.Abs(frame["LipSuckUpperLeft"] - MathF.Min(1 - MathF.Pow(leftSuppressor, 1f / 6), weights[45])) < .00001,
                "The documented source-specific upper left suck mapping changed.");
            Check(MathF.Abs(frame["LipSuckUpperRight"] - MathF.Min(1 - MathF.Pow(rightSuppressor, 1f / 6), weights[47])) < .00001,
                "The documented source-specific upper right suck mapping changed.");
            Publish(available: false);
            var lost = source.Read();
            Check(!lost.Keys.Any(key => key.StartsWith("Lip", StringComparison.Ordinal) || key.StartsWith("Mouth", StringComparison.Ordinal)),
                "An unavailable native lower face retained lip output.");
            weights[38] = .72f;
            Publish(available: true);
            Check(source.Read()["MouthPressLeft"] == .72f, "Native lip recovery reused a previous sample.");
            if (steam)
            {
                now += 501;
                Check(source.Read().Count == 0, "Expired Steam lip samples remained available.");
            }

            void Publish(bool available)
            {
                if (steam)
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    var input = (SteamOscSource)typeof(VrchatFaceSource).GetField("_steam", flags)!.GetValue(source)!;
                    for (int i = 34; i <= 54; i++) input.ParseDatagram(Packet("/sl/xrfb/facew/" + SteamOscSource.ExpressionNames[i], weights[i]), now);
                    input.ParseDatagram(Packet("/sl/xrfb/facec/LowerFace", available ? 1 : 0), now);
                    return;
                }
                var bytes = new byte[360];
                bytes[0] = available ? (byte)1 : (byte)0;
                for (int i = 0; i < weights.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(4 + i * 4), weights[i]);
                view!.WriteArray(0, bytes, 0, bytes.Length);
            }
        }
        checks += CheckCameraTongueClosure();
        return checks;

        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }
    }

    private static int CheckCameraTongueClosure()
    {
        int checks = 0;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (bool steam in new[] { false, true })
        {
            if (!steam && !OperatingSystem.IsWindows()) continue;
            long now = 1000;
            string mapName = "QproCameraTongueLipFixture." + Guid.NewGuid();
            using var map = steam ? null : MemoryMappedFile.CreateNew(mapName, 360);
            using var view = map?.CreateViewAccessor();
            using var sender = new UdpClient(AddressFamily.InterNetwork);
            using var source = new VrchatFaceSource(steam, mapName, new(0, 0, 0, 0, null), () => now,
                loadPreferences: false, enableGaze: false, enableTongue: true, enablePupils: false);
            var selection = new VrchatFaceSelection(false, true, false, false, false, false);
            source.SetFaceAdjustments(selection);
            var tongue = (UdpClient)typeof(VrchatFaceSource).GetField("_tongueSocket", flags)!.GetValue(source)!;
            var endpoint = (IPEndPoint)tongue.Client.LocalEndPoint!;
            float jaw = .5f, closure = .8f;
            Publish(available: true);
            var baseline = source.Read();
            Verify(baseline, .8f, .5f, "native baseline");
            SendTongue(.6f);
            var legacy = source.Read();
            Verify(legacy, closure, jaw, "legacy bit0-only tongue preserves native closure");
            Check(legacy["TongueOut"] == .6f, "The legacy camera packet stopped providing tongue output.");
            SendTongue(.6f, mouthEvidence: true);
            var corrected = source.Read();
            Verify(corrected, 0, .5f, "genuine camera extension at an open native jaw");
            Check(corrected["TongueOut"] == .6f, "The closure fixture did not accept the actual camera tongue packet.");
            foreach (var entry in baseline.Where(entry => entry.Key != "MouthClosed" && !entry.Key.StartsWith("Tongue", StringComparison.Ordinal)))
                Check(corrected.TryGetValue(entry.Key, out float value) && value == entry.Value,
                    "Camera tongue closure changed an unrelated native expression: " + entry.Key);
            SendTongue(.6f);
            Verify(source.Read(), closure, jaw, "a legacy packet clears previous qualified mouth evidence");
            SendTongue(.6f, mouthEvidence: true);
            Verify(source.Read(), 0, jaw, "qualified camera mouth evidence restores closure correction");

            jaw = .35f;
            Publish(available: true);
            Verify(source.Read(), 0, .35f, "native jaw continues updating during visible tongue");
            jaw = .04f;
            Publish(available: true);
            Verify(source.Read(), closure, .04f, "closed-jaw pucker preserves native closure");
            jaw = .5f;
            Publish(available: true);
            SendTongue(.12f, mouthEvidence: true);
            Verify(source.Read(), closure * .5f, jaw, "small genuine extension partially eases closure");
            jaw = .16f;
            Publish(available: true);
            Verify(source.Read(), closure * .75f, jaw, "partial native jaw opening gently eases closure");
            jaw = .5f;
            Publish(available: true);
            SendTongue(.02f, mouthEvidence: true);
            Verify(source.Read(), closure, jaw, "tiny extension preserves native closure");
            SendTongue(0, mouthEvidence: true);
            Verify(source.Read(), closure, jaw, "zero extension preserves native closure");
            SendTongue(.6f, mouthEvidence: true);
            Verify(source.Read(), 0, jaw, "accepted extension resumes closure correction");
            SendTongue(.6f, enabled: false);
            Verify(source.Read(), closure, jaw, "off packet immediately restores native closure");
            SendTongue(.6f, mouthEvidence: true);
            Verify(source.Read(), 0, jaw, "closure correction before packet expiry");
            now += 301;
            Publish(available: true);
            Verify(source.Read(), closure, jaw, "stale camera packet immediately restores current native closure");
            SendTongue(.6f, mouthEvidence: true);
            Verify(source.Read(), 0, jaw, "closure correction before feature deselection");
            source.SetFaceAdjustments(selection with { Tongue = false });
            Verify(source.Read(), closure, jaw, "feature deselection immediately restores native closure");
            source.SetFaceAdjustments(selection);
            source.Read(); // Discard packets from the disabled interval before fresh output.
            SendTongue(.6f);
            Publish(available: false);
            var unavailable = source.Read();
            Check(unavailable.GetValueOrDefault("TongueOut") == .6f, "Camera tongue did not remain independent of unavailable native lower face.");
            Check(!unavailable.ContainsKey("JawOpen") && !unavailable.ContainsKey("MouthClosed"),
                "Camera tongue manufactured jaw or mouth closure without valid native lower-face input.");

            jaw = .46f;
            Publish(available: true);
            SendTongue(.6f);
            Verify(source.Read(), closure, jaw, "observed jaw before a brief native dropout");
            now += 40;
            Publish(available: false);
            var bridged = source.Read();
            Check(bridged.TryGetValue("JawOpen", out float held) && held == .46f,
                "A 40ms native dropout did not preserve the previously observed open jaw.");
            Check(bridged.GetValueOrDefault("TongueOut") == .6f &&
                !bridged.Keys.Any(key => key.StartsWith("Mouth", StringComparison.Ordinal) || key.StartsWith("Lip", StringComparison.Ordinal)),
                "The brief native dropout retained stale lips or lost fresh camera tongue.");
            now += 41;
            var expiredBridge = source.Read();
            Check(!expiredBridge.ContainsKey("JawOpen") && expiredBridge.GetValueOrDefault("TongueOut") == .6f,
                "Jaw continuity outlived 80ms while camera tongue remained fresh.");
            jaw = .29f;
            Publish(available: true);
            Verify(source.Read(), closure, jaw, "native rebound replaces the brief hold exactly");
            now += 20;
            Publish(available: false);
            SendTongue(.6f, enabled: false);
            Check(!source.Read().ContainsKey("JawOpen"), "An explicit Off retained the previously held jaw.");
            SendTongue(.6f);
            Check(!source.Read().ContainsKey("JawOpen"), "Re-enabling without a new native sample resurrected an old jaw.");

            jaw = .38f;
            Publish(available: true);
            Verify(source.Read(), closure, jaw, "native jaw before queued Off/On packets");
            now += 20;
            Publish(available: false);
            SendTongue(.6f, enabled: false);
            SendTongue(.6f);
            Check(!source.Read().ContainsKey("JawOpen"), "Queued Off then On packets reused a jaw observed before Off.");

            jaw = .33f;
            Publish(available: true);
            source.Read();
            now += 20;
            Publish(available: false);
            source.SetFaceAdjustments(selection with { Tongue = false });
            Check(!source.Read().ContainsKey("JawOpen"), "Deselecting camera tongue retained jaw continuity.");
            source.SetFaceAdjustments(selection);
            source.Read();
            SendTongue(.6f);
            Check(!source.Read().ContainsKey("JawOpen"), "Reselecting camera tongue resurrected a jaw from the previous selection.");

            jaw = .04f;
            Publish(available: true);
            Verify(source.Read(), closure, jaw, "observed closed jaw before native dropout");
            now += 20;
            Publish(available: false);
            Check(!source.Read().ContainsKey("JawOpen"), "A closed native sample was invented into an open held jaw.");

            jaw = .47f;
            SendTongue(0);
            Publish(available: true);
            Verify(source.Read(), closure, jaw, "open native jaw while active camera tongue is hidden");
            now += 20;
            Publish(available: false);
            SendTongue(.6f);
            Check(source.Read().GetValueOrDefault("JawOpen") == .47f,
                "Native loss exactly at camera tongue onset discarded the just-observed open jaw.");
            now += 60;
            Check(source.Read().GetValueOrDefault("JawOpen") == .47f,
                "Tongue-onset continuity did not last through the existing 80ms observation window.");
            now++;
            Check(!source.Read().ContainsKey("JawOpen"), "Tongue onset restarted the native jaw's 80ms lifetime.");

            SendTongue(0, enabled: false);
            jaw = .49f;
            Publish(available: true);
            Verify(source.Read(), closure, jaw, "open native jaw while camera session is off");
            now += 20;
            Publish(available: false);
            SendTongue(.6f);
            Check(!source.Read().ContainsKey("JawOpen"),
                "A first camera packet reused a jaw observed outside the active camera session.");

            jaw = .52f;
            Publish(available: true);
            SendTongue(0);
            source.Read();
            now += 10;
            jaw = .02f;
            Publish(available: true);
            SendTongue(.6f);
            Verify(source.Read(), closure, jaw, "real native closure exactly at camera tongue onset");
            now += 10;
            Publish(available: false);
            Check(!source.Read().ContainsKey("JawOpen"), "A real onset closure retained the earlier open observation.");

            jaw = .44f;
            Publish(available: true);
            SendTongue(0);
            source.Read();
            now += 20;
            Publish(available: false);
            Check(!source.Read().ContainsKey("JawOpen"), "Hidden camera tongue bridged an ordinary native loss.");
            SendTongue(.6f);
            Check(!source.Read().ContainsKey("JawOpen"), "Later extension resurrected a jaw after hidden native loss.");

            jaw = .45f;
            Publish(available: true);
            SendTongue(0);
            source.Read();
            now += 20;
            Publish(available: false);
            SendTongue(0, enabled: false);
            SendTongue(.6f);
            Check(!source.Read().ContainsKey("JawOpen"), "Off/On preserved a jaw cached while camera tongue was hidden.");

            void Verify(IReadOnlyDictionary<string, float> frame, float expectedClosure, float expectedJaw, string context)
            {
                Check(frame.TryGetValue("MouthClosed", out float mouth) && MathF.Abs(mouth - expectedClosure) < .00001,
                    $"{(steam ? "Steam" : "VD")} {context}: unexpected native mouth closure.");
                Check(frame.TryGetValue("JawOpen", out float opening) && opening == expectedJaw,
                    $"{(steam ? "Steam" : "VD")} {context}: native jaw was changed.");
                Check(frame["LipPuckerUpperLeft"] == .2f && frame["LipPuckerLowerRight"] == .3f &&
                    frame["LipFunnelUpperLeft"] == .27f && frame["MouthPressLeft"] == .41f,
                    "Tongue aperture changed native pucker, funnel or press values.");
            }

            void Publish(bool available)
            {
                if (steam)
                {
                    var input = (SteamOscSource)typeof(VrchatFaceSource).GetField("_steam", flags)!.GetValue(source)!;
                    foreach (var (name, value) in new[] { ("JawDrop", jaw), ("LipsToward", closure), ("LipPuckerL", .2f),
                        ("LipPuckerR", .3f), ("LipFunnelerLt", .27f), ("LipPressorL", .41f), ("TongueOut", .13f) })
                        input.ParseDatagram(Packet("/sl/xrfb/facew/" + name, value), now);
                    input.ParseDatagram(Packet("/sl/xrfb/facec/LowerFace", available ? 1 : 0), now);
                    return;
                }
                var bytes = new byte[360];
                bytes[0] = available ? (byte)1 : (byte)0;
                foreach (var (index, value) in new[] { (24, jaw), (50, closure), (40, .2f), (41, .3f), (35, .27f), (38, .41f), (68, .13f) })
                    BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(4 + index * 4), value);
                view!.WriteArray(0, bytes, 0, bytes.Length);
            }

            void SendTongue(float extension, bool enabled = true, bool mouthEvidence = false)
            {
                var packet = new byte[56];
                "QPTO"u8.CopyTo(packet);
                packet[4] = 1;
                packet[5] = enabled ? (byte)(mouthEvidence ? 3 : 1) : (byte)0;
                BinaryPrimitives.WriteSingleLittleEndian(packet.AsSpan(8), extension);
                sender.Send(packet, endpoint);
                if (!tongue.Client.Poll(1_000_000, SelectMode.SelectRead))
                    throw new IOException("The isolated camera tongue packet did not arrive.");
            }
        }
        return checks;

        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }
    }

    private static byte[] Packet(string address, float value)
    {
        int size = (address.Length + 4) & ~3;
        var packet = new byte[size + 8];
        Encoding.ASCII.GetBytes(address, packet);
        packet[size] = (byte)',';
        packet[size + 1] = (byte)'f';
        BinaryPrimitives.WriteSingleBigEndian(packet.AsSpan(size + 4), value);
        return packet;
    }
}
