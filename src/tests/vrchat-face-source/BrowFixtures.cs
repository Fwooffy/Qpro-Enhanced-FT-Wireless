using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Text;
using Qpro.GazeBridge;
using Qpro.Shared;
using QproFaceTracking.Hub;

internal static class BrowFixtures
{
    internal static int Run()
    {
        int checks = 0;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        foreach (bool steam in new[] { false, true })
        foreach (bool idle in new[] { false, true })
        {
            string name = "QproBrowFixture." + Guid.NewGuid();
            long now = 1000;
            using var map = OperatingSystem.IsWindows() && !steam ? MemoryMappedFile.CreateNew(name, 360) : null;
            using var view = map?.CreateViewAccessor();
            if (!steam && view is null) continue;
            using var source = new VrchatFaceSource(steam, name, new(0, 0, 0, 0, null), () => now,
                loadPreferences: false, enableGaze: false, enableTongue: false, enablePupils: false, unadjustedNative: idle);
            var selection = new VrchatFaceSelection(false, false, false, true, false, false);
            source.SetFaceAdjustments(selection);
            var settings = typeof(VrchatFaceSource).GetField("_eyebrows", flags)!;
            settings.SetValue(source, new EyebrowSettings(true, 2));
            float[] weights = new float[70];
            (string Source, int Index, string Output)[] brows =
            [
                ("BrowLowererL", 0, "BrowLowererLeft"), ("BrowLowererR", 1, "BrowLowererRight"),
                ("InnerBrowRaiserL", 22, "BrowInnerUpLeft"), ("InnerBrowRaiserR", 23, "BrowInnerUpRight"),
                ("OuterBrowRaiserL", 57, "BrowOuterUpLeft"), ("OuterBrowRaiserR", 58, "BrowOuterUpRight")
            ];
            for (int i = 0; i < brows.Length; i++) weights[brows[i].Index] = .2f + i * .1f;
            weights[24] = .4f;
            Publish(upper: true);
            Verify(source.Read(), gain: idle ? 1 : 2);
            source.SetFaceAdjustments(selection with { Brows = false });
            Verify(source.Read(), gain: 1);
            source.SetFaceAdjustments(selection);
            settings.SetValue(source, new EyebrowSettings(true, .5f));
            Verify(source.Read(), gain: idle ? 1 : .5f);
            settings.SetValue(source, new EyebrowSettings(false, 3));
            Verify(source.Read(), gain: 1);
            Publish(upper: false);
            var unavailable = source.Read();
            Check(!unavailable.Keys.Any(key => key.StartsWith("Brow", StringComparison.Ordinal)), "Unavailable upper face retained a brow output.");
            Check(unavailable.TryGetValue("JawOpen", out float jaw) && jaw == .4f, "Brow availability suppressed the valid lower face.");
            if (steam)
            {
                now += 501;
                Check(!source.Read().Keys.Any(key => key.StartsWith("Brow", StringComparison.Ordinal)), "Expired Steam source retained a brow output.");
            }

            void Verify(IReadOnlyDictionary<string, float> frame, float gain)
            {
                foreach (var brow in brows)
                    Check(frame.TryGetValue(brow.Output, out float actual) && MathF.Abs(actual - Math.Min(1, weights[brow.Index] * gain)) < .00001,
                        $"{(steam ? "Steam" : "VD")} {(idle ? "idle" : "active")} {brow.Output} did not apply gain {gain}.");
                Check(frame["JawOpen"] == .4f, "Brow gain changed the native jaw.");
            }

            void Publish(bool upper)
            {
                if (steam)
                {
                    var input = (SteamOscSource)typeof(VrchatFaceSource).GetField("_steam", flags)!.GetValue(source)!;
                    foreach (var brow in brows) input.ParseDatagram(Packet("/sl/xrfb/facew/" + brow.Source, weights[brow.Index]), now);
                    input.ParseDatagram(Packet("/sl/xrfb/facew/JawDrop", .4f), now);
                    input.ParseDatagram(Packet("/sl/xrfb/facec/UpperFace", upper ? 1 : 0), now);
                    input.ParseDatagram(Packet("/sl/xrfb/facec/LowerFace", 1), now);
                    return;
                }
                byte[] bytes = new byte[360];
                bytes[0] = 1;
                bytes[1] = upper ? (byte)1 : (byte)0;
                for (int i = 0; i < weights.Length; i++) BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(4 + i * 4), weights[i]);
                view!.WriteArray(0, bytes, 0, bytes.Length);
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
        byte[] bytes = new byte[size + 8];
        Encoding.ASCII.GetBytes(address, bytes);
        bytes[size] = (byte)',';
        bytes[size + 1] = (byte)'f';
        BinaryPrimitives.WriteSingleBigEndian(bytes.AsSpan(size + 4), value);
        return bytes;
    }
}
