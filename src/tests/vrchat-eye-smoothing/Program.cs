using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using QproFaceTracking.Hub;

int checks = 0;
var time = new ManualTime();
var filter = new VrchatGazeSmoothing(time);
var frame = Frame(.3f, -.2f);
Check(ReferenceEquals(frame, filter.Apply(frame, 0)), "Off returns the original snapshot exactly.");
filter.Apply(Frame(0, 0), 100);
double rawEnergy = 0, smoothedEnergy = 0;
for (int i = 0; i < 180; i++)
{
    time.Advance(.02);
    float noise = i % 2 == 0 ? .03f : -.03f;
    var smoothed = filter.Apply(Frame(noise, -noise), 100);
    if (i > 20)
    {
        rawEnergy += noise * noise;
        smoothedEnergy += Math.Pow(smoothed["EyeLeftX"], 2);
    }
    Check(Math.Abs(smoothed["EyeLeftX"] + smoothed["EyeRightX"]) < .000001,
        "Each eye keeps its own opposing direction without averaging the eyes.");
}
Check(smoothedEnergy < rawEnergy * .08, "Synthetic alternating jitter loses over 92% of angle variance at 100%.");
float firstStep = 0, settledStep = 0;
for (int i = 0; i < 6; i++)
{
    time.Advance(.02);
    var result = filter.Apply(Frame(.6f, -.5f), 100);
    if (i == 0) firstStep = result["EyeLeftX"];
    settledStep = result["EyeLeftX"];
}
Check(firstStep > .2f && firstStep < .6f, "A deliberate step responds on the next sample while retaining some damping.");
Check(settledStep > .54f, "A 0.6-radian step reaches over 90% within 120 ms with no frame backlog.");

filter.Reset();
var initial = filter.Apply(frame, 100);
Check(initial["EyeLeftX"] == frame["EyeLeftX"], "A new filter starts at the current pose.");
foreach (string name in new[] { "EyeLeftOpenness", "EyeRightOpenness", "EyeLeftPupil", "BrowInnerUpLeft", "CheekPuffLeft", "TongueOut", "JawOpen" })
    Check(initial[name] == frame[name], name + " is never smoothed.");
time.Advance(.02);
var missing = new Dictionary<string, float>(frame);
foreach (string name in missing.Keys.Where(name => name.StartsWith("EyeLeft") && name != "EyeLeftOpenness" && name != "EyeLeftPupil").ToArray())
    missing.Remove(name);
filter.Apply(missing, 100);
time.Advance(.02);
Check(filter.Apply(Frame(-.7f, -.2f), 100)["EyeLeftX"] == -.7f, "A missing eye resumes at its new pose immediately.");
var invalid = Frame(.9f, -.2f);
invalid["EyeLeftX"] = float.NaN;
invalid["EyeLeftDirectionX"] = float.PositiveInfinity;
time.Advance(.02);
var invalidResult = filter.Apply(invalid, 100);
Check(!invalidResult.ContainsKey("EyeLeftX") && !invalidResult.ContainsKey("EyeLeftDirectionX"), "Non-finite eyes are discarded and cannot contaminate state.");
time.Advance(.02);
Check(filter.Apply(Frame(.8f, -.2f), 100)["EyeLeftX"] == .8f, "Invalid gaze resets the lane.");
var invalidBoth = Frame(.8f, .8f);
invalidBoth["EyeLeftDirectionX"] = invalidBoth["EyeRightDirectionX"] = float.NaN;
var rejected = filter.Apply(invalidBoth, 100);
Check(VrchatGazeDirection.Read(rejected, "EyeLeft") is null && VrchatGazeDirection.Read(rejected, "EyeRight") is null,
    "Invalid anatomical vectors cannot fall back to stale historical gaze angles.");
time.Advance(.4);
Check(filter.Apply(Frame(-.8f, .4f), 100)["EyeLeftX"] == -.8f, "A stale clock gap starts at the newest gaze.");
filter.Apply(Frame(1, 1), 0);
time.Advance(.02);
Check(filter.Apply(Frame(-1, -1), 100)["EyeLeftX"] == -1, "Off then on discards previous state.");
time.Advance(.02);
Check(filter.Apply(Frame(.2f, .4f), 50)["EyeLeftX"] == .2f, "Changing slider strength resets old state.");
Check(ReferenceEquals(frame, filter.Apply(frame, -1)), "Negative strength is bounded to off.");

CheckCadence();
CheckPreferences();
CheckOutputFormats();
await CheckSession();
Console.WriteLine($"Direct eye smoothing passed {checks} checks (synthetic gaze and local UDP only).");

void CheckCadence()
{
    float Run(double step)
    {
        var clock = new ManualTime();
        var smoothing = new VrchatGazeSmoothing(clock);
        smoothing.Apply(Frame(0, 0), 100);
        float value = 0;
        for (int i = 0; i < (int)Math.Round(.2 / step); i++)
        {
            clock.Advance(step);
            value = smoothing.Apply(Frame(.03f, .03f), 100)["EyeLeftX"];
        }
        return value;
    }
    Check(Math.Abs(Run(.01) - Run(.02)) < .0005, "Equivalent elapsed time produces comparable damping at 50 and 100 Hz.");
}

void CheckPreferences()
{
    string folder = Path.Combine(Path.GetTempPath(), "QproEyeSmoothing." + Guid.NewGuid().ToString("N"));
    try
    {
        Check(HubEyeSmoothingPreference.Load(folder) == 0, "Absent preference defaults to off.");
        HubEyeSmoothingPreference.Save(37, folder);
        Check(HubEyeSmoothingPreference.Load(folder) == 37, "Strength round trips in an isolated configuration directory.");
        HubEyeSmoothingPreference.Save(800, folder);
        Check(HubEyeSmoothingPreference.Load(folder) == 100, "Saved strength is bounded.");
        File.WriteAllText(Path.Combine(folder, "direct-eye-smoothing.txt"), "-25");
        Check(HubEyeSmoothingPreference.Load(folder) == 0, "Loaded strength is bounded.");
        File.WriteAllText(Path.Combine(folder, "direct-eye-smoothing.txt"), "NaN");
        Check(HubEyeSmoothingPreference.Load(folder) == 0, "Malformed settings default to off.");
    }
    finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
}

void CheckOutputFormats()
{
    var clock = new ManualTime();
    var smoothing = new VrchatGazeSmoothing(clock);
    smoothing.Apply(Frame(0, 0), 100);
    clock.Advance(.02);
    var raw = Frame(.5f, -.4f);
    var smoothed = smoothing.Apply(raw, 100);
    using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    receiver.Client.ReceiveTimeout = 2000;
    var endpoint = (IPEndPoint)receiver.Client.LocalEndPoint!;
    const string legacy = "/avatar/parameters/v2/EyeLeftX";
    using (var output = new VrchatFaceOutput(endpoint, new Dictionary<string, string> { [legacy] = "f" }))
    {
        output.Send(smoothed);
        var packet = ReceiveSync(receiver, legacy);
        Check(Math.Abs(BinaryPrimitives.ReadSingleBigEndian(packet.AsSpan(^4)) - smoothed["EyeLeftX"]) < .000001,
            "Historical avatar parameters receive their smoothed angle lane.");
    }
    using (var output = new VrchatFaceOutput(endpoint, new Dictionary<string, string>(), nativeFace: true))
    {
        output.Send(smoothed);
        byte[] blob = ReceiveSync(receiver, "/tracking/face/v1");
        int offset = Array.IndexOf(blob, (byte)',');
        offset += 8; // padded ,b tag followed by blob length
        Check(blob[offset + 5] == (byte)(smoothed["EyeLeftDirectionX"] * 255)
            && blob[offset + 5] != (byte)(raw["EyeLeftDirectionX"] * 255), "Native face v1 gaze uses smoothed physical directions.");
        Check(blob[offset + 9] == (byte)((1 - raw["EyeLeftOpenness"]) * 255), "Native blink bytes remain immediate.");
    }
    using (var output = new VrchatFaceOutput(endpoint, new Dictionary<string, string> { ["/tracking/eye/LeftRightVec"] = "ffffff" }))
    {
        output.Send(smoothed);
        byte[] packet = ReceiveSync(receiver, "/tracking/eye/LeftRightVec");
        Check(Math.Abs(BinaryPrimitives.ReadSingleBigEndian(packet.AsSpan(^24)) - smoothed["EyeLeftDirectionX"]) < .000001,
            "Built-in vector gaze receives the same smoothed physical directions.");
    }
}

async Task CheckSession()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var endpoint = (IPEndPoint)receiver.Client.LocalEndPoint!;
    const string gaze = "/avatar/parameters/v2/EyeLeftX";
    VrchatOscTarget target = new(endpoint, new Dictionary<string, string> { [gaze] = "f" }) { AvatarId = "a" };
    IReadOnlyDictionary<string, float> current = Frame(0, 0);
    long revision = 0;
    int avatarChange = 0;
    Task<VrchatOscTarget?> Refresh(VrchatOscTarget _, CancellationToken token)
    {
        if (Interlocked.Exchange(ref avatarChange, 0) != 0)
        {
            Volatile.Write(ref target, target with { AvatarId = "b" });
            Volatile.Write(ref current, Frame(-.8f, 0));
        }
        return Task.FromResult<VrchatOscTarget?>(Volatile.Read(ref target));
    }
    var session = new VrchatFaceSession(() => Volatile.Read(ref current), new MemoryStream(), _ => { },
        _ => Task.FromResult<VrchatOscTarget?>(Volatile.Read(ref target)),
        Refresh, TimeSpan.FromMilliseconds(30),
        gazeRevision: () => Volatile.Read(ref revision));
    session.UpdateEyeSmoothing(100);
    async Task<float> Next(Func<float, bool> accept)
    {
        while (true)
        {
            byte[] bytes = (await receiver.ReceiveAsync(timeout.Token)).Buffer;
            if (Address(bytes) != gaze) continue;
            float value = BinaryPrimitives.ReadSingleBigEndian(bytes.AsSpan(^4));
            if (accept(value)) return value;
        }
    }
    try
    {
        await Next(v => v == 0);
        Volatile.Write(ref current, Frame(.6f, 0));
        float moved = await Next(v => v > 0);
        Check(moved < .6f, "The running session applies smoothing before direct output.");
        Volatile.Write(ref current, new Dictionary<string, float>());
        await Next(v => v == 0);
        Volatile.Write(ref current, Frame(-.7f, 0));
        Check(await Next(v => v < 0) == -.7f, "Source loss resets history before the first returning frame.");

        // Revision changes identify native/camera gaze handovers in one source.
        Volatile.Write(ref current, Frame(.8f, 0));
        Interlocked.Increment(ref revision);
        Check(await Next(v => v > 0) == .8f, "Native/camera source handovers discard old gaze.");
        Volatile.Write(ref avatarChange, 1);
        await session.RequestRefreshAsync(timeout.Token);
        Check(await Next(v => v < 0) == -.8f, "An avatar change starts its writer at the newest pose without old-avatar history.");
        session.UpdateSelection(new(false, false, false, false, false, false));
        Volatile.Write(ref current, Frame(.75f, 0));
        Check(await Next(v => v > 0) == .75f, "Selection changes reset the session filter.");
        session.UpdateEyeSmoothing(0);
        Volatile.Write(ref current, Frame(.9f, 0));
        Check(await Next(v => v > .85f) == .9f, "Turning the slider off updates an active session immediately.");
    }
    finally { await session.StopAsync(); }
}

static Dictionary<string, float> Frame(float left, float right)
{
    var values = new Dictionary<string, float>
    {
        ["EyeLeftX"] = left, ["EyeLeftY"] = 0, ["EyeRightX"] = right, ["EyeRightY"] = 0,
        ["EyeLeftOpenness"] = .25f, ["EyeRightOpenness"] = .8f, ["EyeLeftPupil"] = .7f,
        ["BrowInnerUpLeft"] = .4f, ["CheekPuffLeft"] = .5f, ["TongueOut"] = .6f, ["JawOpen"] = .2f
    };
    VrchatGazeDirection.FromCamera(left, 0).Write(values, "EyeLeft");
    VrchatGazeDirection.FromCamera(right, 0).Write(values, "EyeRight");
    return values;
}

void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    checks++;
}

static string Address(byte[] packet) => Encoding.ASCII.GetString(packet, 0, Array.IndexOf(packet, (byte)0));
static byte[] ReceiveSync(UdpClient receiver, string address)
{
    while (true)
    {
        IPEndPoint? sender = null;
        byte[] packet = receiver.Receive(ref sender);
        if (Address(packet) == address) return packet;
    }
}

sealed class ManualTime : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => 1_000_000;
    public override long GetTimestamp() => _ticks;
    internal void Advance(double seconds) => _ticks += (long)(seconds * TimestampFrequency);
}
