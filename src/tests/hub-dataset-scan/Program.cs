using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using QproFaceTracking.Hub;

internal static class DatasetScanTests
{
    [STAThread]
    private static void Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "qpro-dataset-scan-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(root, "captures"));
        try
        {
            var types = new[] { "lower-face-refinement-v1", "tongue-stereo-arc-v3", "lower-face-stills-v1", "unknown" };
            for (var i = 0; i < 64; i++)
            {
                var stem = Path.Combine(root, "captures", "session-" + i);
                File.WriteAllText(stem + ".qpcap", "fixture");
                File.WriteAllText(stem + ".qpsession.json", JsonSerializer.Serialize(new {
                    sessionType = types[i % types.Length], completed = i % 3 != 0,
                    displayName = "Session " + i, samples = Enumerable.Range(0, 1500).Select(n => new { frame = n, label = "fixture" }).ToArray()
                }));
            }
            File.WriteAllText(Path.Combine(root, "captures", "broken.qpsession.json"), "invalid");
            // No constructor, window, preferences, ADB, or installed runtime needed.
            var form = (HubForm)RuntimeHelpers.GetUninitializedObject(typeof(HubForm));
            typeof(HubForm).GetField("_root", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(form, root);
            var find = typeof(HubForm).GetMethod("FindDatasets", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var read = typeof(HubForm).GetMethod("ReadDatasets", BindingFlags.Instance | BindingFlags.NonPublic)!;
            object[] Find(TongueDatasetKind kind) => ((IEnumerable)find.Invoke(form, [kind, false, null])!).Cast<object>().ToArray();
            object[] Read() => ((IEnumerable)read.Invoke(form, [null, false, null])!).Cast<object>().ToArray();
            var snapshot = Read();
            foreach (var kind in Enum.GetValues<TongueDatasetKind>())
            {
                var old = Find(kind);
                var current = snapshot.Cast<ITuple>().Where(entry => Equals(entry[0], kind)).Select(entry => entry[1]).ToArray();
                if (!old.SequenceEqual(current) || old.Length != 16) throw new Exception("Snapshot changed dataset contents or ordering: " + kind);
                if (old.Cast<DatasetInfo>().Any(dataset => dataset.SampleCount != 1500 || dataset.PoseCount is not null))
                    throw new Exception("An older journal without pose identifiers reported invented pose counts.");
            }
            void Baseline() { foreach (var kind in Enum.GetValues<TongueDatasetKind>()) { Find(kind); Find(kind); } }
            void Optimized() { Read(); }
            Baseline(); Optimized();
            var oldTimes = new List<double>(); var newTimes = new List<double>();
            for (var i = 0; i < 9; i++)
            {
                var timer = Stopwatch.StartNew(); Baseline(); oldTimes.Add(timer.Elapsed.TotalMilliseconds);
                timer.Restart(); Optimized(); newTimes.Add(timer.Elapsed.TotalMilliseconds);
            }
            double Median(List<double> values) => values.Order().ElementAt(values.Count / 2);
            Console.WriteLine($"PASS: all kinds, unknown/corrupt exclusion, ordering; 64 sessions x 1500 samples, 9 paired warm runs. Six-scan median={Median(oldTimes):F2} ms; shared-scan median={Median(newTimes):F2} ms.");

            string stemPath = Path.Combine(root, "captures", "focused");
            File.WriteAllText(stemPath + ".qpcap", "fixture");
            File.WriteAllText(stemPath + ".qplabel.jsonl", "fixture");
            DatasetInfo? Scan(string json)
            {
                File.WriteAllText(stemPath + ".qpsession.json", json);
                return Find(TongueDatasetKind.Focused).Cast<DatasetInfo>().SingleOrDefault(d => d.CapturePath == stemPath + ".qpcap");
            }
            const string focused = "tongue-stereo-arc-v3";
            var original = Scan(JsonSerializer.Serialize(new
            {
                sessionType = focused, completed = true,
                prompts = Enumerable.Range(0, 10).Select(index => new { name = $"Arc {index}" }),
                samples = new[] { new { frameIndex = 0 } },
            }));
            if (original is not { LegacyDiagonalOnly: true, ReadyToTrain: true, PoseCount: null })
                throw new Exception("Original focused recordings lost their legacy routing.");

            var expanded = Scan(JsonSerializer.Serialize(new
            {
                sessionType = focused, completed = true,
                prompts = new[] { new { name = "Mid diagonal upper-left", minimum_captures = 4 } },
                samples = Enumerable.Range(0, 4).Select(index => new { frameIndex = index, promptIndex = 0, excluded = index == 3 }),
            }));
            if (expanded is not { SampleCount: 3, PoseCount: 1, MissingRequiredPoses: 1, ReadyToTrain: false })
                throw new Exception("A focused recording made before the summary field counted an undone still.");
            foreach (var bad in new[] { """{"excluded":"false"}""", """{"promptIndex":-1}""", """{"promptIndex":1e50}""", "null" })
            {
                string journal = $$$"""{"sessionType":"tongue-stereo-arc-v3","completed":true,"samples":[{{{bad}}}]}""";
                if (Scan(journal) is not null) throw new Exception("Malformed sample was accepted: " + bad);
            }
            Console.WriteLine("PASS: legacy pose counts, diagonal-only routing, focused minimums, malformed samples.");
        }
        finally { Directory.Delete(root, true); }
    }
}
