using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using QproFaceTracking.Hub;

int checks = 0;
var empty = VrchatTrackingFilterSettings.Empty;
var leftGain = new VrchatTrackingFilterRule(Enabled: true, Gain: 150);
var time = new ManualTime();
var filters = new VrchatTrackingFilters(time);
var frame = Frame(.35f, .44f);
Check(ReferenceEquals(filters.Apply(frame, empty), frame), "The default keeps the original frame.");
Check(ReferenceEquals(filters.Apply(frame, empty.With("blinks", VrchatTrackingFilterRule.Identity)), frame),
    "An enabled identity rule leaves values exact.");

var browSettings = empty.With(VrchatTrackingFilterTargets.LeftBrow, leftGain);
var brows = filters.Apply(frame, browSettings);
Check(Close(brows["BrowInnerUpLeft"], .525f) && brows["BrowInnerUpRight"] == .44f, "Left gain leaves the right brow unchanged.");
Check(brows["EyeLeftOpenness"] == frame["EyeLeftOpenness"] && brows["EyeLeftDirectionX"] == frame["EyeLeftDirectionX"]
    && brows["EyeLeftX"] == frame["EyeLeftX"], "A brow rule preserves blink and both gaze conventions.");
var bothBrows = browSettings.With(VrchatTrackingFilterTargets.RightBrow, leftGain with { Gain = 50 });
brows = filters.Apply(frame, bothBrows);
Check(Close(brows["BrowInnerUpLeft"], .525f) && Close(brows["BrowInnerUpRight"], .22f),
    "Left and right have independent gain.");
var overrideSettings = bothBrows.With("BrowInnerUpLeft", leftGain with { Gain = 200, Deadzone = 20, Minimum = 5, Maximum = 35 });
var specific = filters.Apply(frame, overrideSettings);
Check(Close(specific["BrowInnerUpLeft"], .35f) && Close(specific["BrowOuterUpLeft"], .45f),
    "An individual rule takes precedence and enforces its maximum.");
var identityOverride = overrideSettings.With("BrowInnerUpLeft", VrchatTrackingFilterRule.Identity);
Check(filters.Apply(frame, identityOverride)["BrowInnerUpLeft"] == frame["BrowInnerUpLeft"],
    "An identity individual filter can exempt a channel from the group filter.");
Check(filters.Apply(Frame(.12f, .3f), overrideSettings)["BrowInnerUpLeft"] == .05f, "The minimum bounds the deadzone output.");
var blinkSettings = empty.With("blinks", leftGain with { Gain = 50 });
var blinkValues = filters.Apply(frame, blinkSettings);
Check(blinkValues["EyeLeftOpenness"] == .75f && blinkValues["EyeRightOpenness"] == 1, "Gain applies to blink closure relative to an open eye.");
var pupilSettings = empty.With("pupils", leftGain with { Gain = 200 });
var pupils = new Dictionary<string, float> { ["EyeLeftPupil"] = .6f, ["EyeRightPupil"] = .5f };
var dilated = filters.Apply(pupils, pupilSettings);
Check(Close(dilated["EyeLeftPupil"], .7f) && dilated["EyeRightPupil"] == .5f, "Pupil gain preserves the neutral size on either eye.");
pupils["EyeRightPupil"] = .3f;
Check(Close(filters.Apply(pupils, pupilSettings)["EyeRightPupil"], .1f), "Pupil gain can boost constriction.");
var neutralPupils = filters.Apply(pupils, pupilSettings.With("pupils", leftGain with { Gain = 0 }));
Check(neutralPupils.Values.All(value => value == .5f), "Zero pupil gain centers each eye.");
Check(!filters.Apply(Frame(float.NaN, .2f), browSettings).ContainsKey("BrowInnerUpLeft"), "Non-finite adjusted values are removed.");
Check(filters.Apply(Frame(float.MaxValue, .2f), browSettings)["BrowInnerUpLeft"] == 1, "Finite values stay in range.");
Check(!filters.Apply(new Dictionary<string, float>(), overrideSettings).ContainsKey("BrowInnerUpLeft"),
    "An output minimum cannot create a missing channel.");

var inputRule = new VrchatTrackingFilterRule(Enabled: true, InputMinimum: 25, InputMaximum: 65);
var inputRange = empty.With("BrowInnerUpLeft", inputRule);
Check(Close(filters.Apply(Frame(.45f, 0), inputRange)["BrowInnerUpLeft"], .5f), "Input range maps its midpoint to half strength.");
Check(filters.Apply(Frame(.2f, 0), inputRange)["BrowInnerUpLeft"] == 0
    && filters.Apply(Frame(.8f, 0), inputRange)["BrowInnerUpLeft"] == 1, "Values outside the input range saturate.");
var levels = inputRange.With("BrowInnerUpLeft", inputRule with { Deadzone = 20, Gain = 150, Maximum = 50 });
Check(filters.Apply(Frame(.45f, 0), levels)["BrowInnerUpLeft"] == .5f,
    "Input normalization precedes deadzone and gain, which are followed by output bounds.");
var rangedBlinks = filters.Apply(frame, empty.With("blinks", inputRule));
Check(Close(rangedBlinks["EyeLeftOpenness"], .375f) && rangedBlinks["EyeRightOpenness"] == 1,
    "Input normalization measures blinks from fully open.");
pupils["EyeRightPupil"] = .5f;
var rangedPupils = filters.Apply(pupils, empty.With("pupils", inputRule with { InputMinimum = 10, InputMaximum = 50 }));
Check(Close(rangedPupils["EyeLeftPupil"], .625f) && rangedPupils["EyeRightPupil"] == .5f,
    "Pupil input range uses distance from the neutral midpoint.");
var backwardsRange = inputRange.With("BrowInnerUpLeft", inputRule with { InputMinimum = 80, InputMaximum = 20 });
Check(ReferenceEquals(filters.Apply(frame, backwardsRange), frame), "Reversed input ranges restore identity safely.");
var equalRange = inputRange.With("BrowInnerUpLeft", inputRule with { InputMinimum = 30, InputMaximum = 30 });
Check(ReferenceEquals(filters.Apply(frame, equalRange), frame), "Equal endpoints restore identity safely.");

var smoothSettings = empty.With(VrchatTrackingFilterTargets.LeftBrow, leftGain with { Gain = 100, Smoothing = 150 });
Check(filters.Apply(Frame(0, 0), smoothSettings)["BrowInnerUpLeft"] == 0, "Smoothing starts from the first sample.");
time.Advance(.02);
var smooth = filters.Apply(Frame(.8f, .9f), smoothSettings);
Check(smooth["BrowInnerUpLeft"] is > 0 and < .8f && smooth["BrowInnerUpRight"] == .9f,
    "Only the selected channel is smoothed.");
time.Advance(.02);
var missing = Frame(0, 0);
missing.Remove("BrowInnerUpLeft");
filters.Apply(missing, smoothSettings);
time.Advance(.02);
Check(filters.Apply(Frame(.8f, 0), smoothSettings)["BrowInnerUpLeft"] == .8f, "Missing channels restart at the newest pose.");
time.Advance(.02);
filters.Apply(Frame(float.PositiveInfinity, 0), smoothSettings);
time.Advance(.02);
Check(filters.Apply(Frame(.7f, 0), smoothSettings)["BrowInnerUpLeft"] == .7f, "Invalid channels restart after they recover.");
time.Advance(.4);
Check(filters.Apply(Frame(.1f, 0), smoothSettings)["BrowInnerUpLeft"] == .1f, "A long sample gap discards old history.");
float AtCadence(double interval)
{
    var clock = new ManualTime();
    var smoothing = new VrchatTrackingFilters(clock);
    smoothing.Apply(Frame(0, 0), smoothSettings);
    float value = 0;
    for (int i = 0; i < (int)Math.Round(.2 / interval); i++)
    {
        clock.Advance(interval);
        value = smoothing.Apply(Frame(.8f, 0), smoothSettings)["BrowInnerUpLeft"];
    }
    return value;
}
Check(Close(AtCadence(.04), AtCadence(.01)), "25 Hz and 100 Hz approach the same pose at the same elapsed time.");

var adaptiveRule = new VrchatTrackingFilterRule(Enabled: true, SmoothingMode: VrchatTrackingSmoothing.Adaptive,
    Cutoff: 50, Responsiveness: 100);
var adaptive = empty.With(VrchatTrackingFilterTargets.LeftBrow, adaptiveRule);
Check(filters.Apply(Frame(.4f, 0), adaptive)["BrowInnerUpLeft"] == .4f, "Adaptive smoothing starts on the current pose.");
double jitter = 0;
for (int i = 0; i < 80; i++)
{
    time.Advance(i % 2 == 0 ? .015 : .025);
    float noise = i % 2 == 0 ? .02f : -.02f;
    float value = filters.Apply(Frame(.4f + noise, 0), adaptive)["BrowInnerUpLeft"];
    jitter += Math.Pow(value - .4f, 2);
}
Check(jitter < .005, "Adaptive smoothing damps synthetic alternating jitter at variable cadence.");
float AdaptiveStep(int boost)
{
    var clock = new ManualTime();
    var smoothing = new VrchatTrackingFilters(clock);
    var settings = adaptive.With(VrchatTrackingFilterTargets.LeftBrow, adaptiveRule with { Responsiveness = boost });
    smoothing.Apply(Frame(0, 0), settings);
    clock.Advance(.02);
    return smoothing.Apply(Frame(1, 0), settings)["BrowInnerUpLeft"];
}
Check(AdaptiveStep(100) > AdaptiveStep(0) + .2f && AdaptiveStep(100) < 1,
    "Responsiveness reduces lag during a deliberate movement.");
var adaptiveMissing = Frame(.2f, 0);
adaptiveMissing.Remove("BrowInnerUpLeft");
filters.Apply(adaptiveMissing, adaptive);
time.Advance(.02);
Check(filters.Apply(Frame(.8f, 0), adaptive)["BrowInnerUpLeft"] == .8f, "Missing data clears adaptive speed and pose.");
time.Advance(.4);
Check(filters.Apply(Frame(.3f, 0), adaptive)["BrowInnerUpLeft"] == .3f, "A gap clears adaptive speed and pose.");
var memoryOnly = adaptive.With(VrchatTrackingFilterTargets.LeftBrow,
    adaptiveRule with { SmoothingMode = VrchatTrackingSmoothing.Off, Smoothing = 150 });
Check(ReferenceEquals(filters.Apply(frame, memoryOnly), frame), "Off preserves a remembered fixed duration without applying it.");

var tongueSettings = empty.With("tongue", new(Enabled: true, Smoothing: 150));
var tongue = new Dictionary<string, float> { ["TongueUp"] = .9f, ["TongueDown"] = 0 };
filters.Apply(tongue, tongueSettings);
tongue["TongueUp"] = 0;
tongue["TongueDown"] = 1;
time.Advance(.02);
var tongueShift = filters.Apply(tongue, tongueSettings);
Check(tongueShift["TongueUp"] > 0 && tongueShift["TongueDown"] == 0,
    "Smoothing a reversal resolves opposing tongue strengths to one signed direction.");
time.Advance(.2);
tongueShift = filters.Apply(tongue, tongueSettings);
Check(tongueShift["TongueUp"] == 0 && tongueShift["TongueDown"] > 0, "The tongue can move across the signed axis.");

CheckPreferences();
await CheckNativeFace();
CheckCameraHandover();
await CheckExpressionSources();
await CheckSession();
Console.WriteLine($"Direct expression filters passed {checks} checks (synthetic inputs and loopback UDP).");

void CheckPreferences()
{
    string folder = Path.Combine(Path.GetTempPath(), "QproExpressionFilters." + Guid.NewGuid().ToString("N"));
    try
    {
        Check(HubTrackingFiltersPreference.Load(folder).Rules.Count == 0, "Missing settings default to no filters.");
        var settings = bothBrows.With("JawOpen", adaptiveRule with
        {
            Enabled = false, Deadzone = 12, Smoothing = 91, Maximum = 77, InputMinimum = 15, InputMaximum = 85
        });
        HubTrackingFiltersPreference.Save(settings, folder);
        var restored = HubTrackingFiltersPreference.Load(folder);
        Check(restored.Rules.All(entry => entry.Value == settings.Get(entry.Key)) && restored.Rules.Count == settings.Rules.Count,
            "Independent sides and disabled edits round-trip.");
        string path = Directory.GetFiles(folder).Single();
        File.WriteAllText(path,
            """{"left-brow":{"Enabled":true,"Gain":-1,"Smoothing":999,"Minimum":40,"Maximum":-2},"EyeLeftX":{"Enabled":true,"Gain":10}}""");
        restored = HubTrackingFiltersPreference.Load(folder);
        var clamped = restored.Get(VrchatTrackingFilterTargets.LeftBrow);
        Check(clamped.Gain == 0 && clamped.Smoothing == 500 && clamped.Minimum == 40 && clamped.Maximum == 40,
            "Out-of-bounds rule fields are bounded.");
        Check(clamped.SmoothingMode == VrchatTrackingSmoothing.Fixed && clamped.InputMinimum == 0 && clamped.InputMaximum == 100,
            "An old rule retains fixed smoothing and its full input range.");
        Check(restored.Rules.Count == 1, "Unsupported targets are ignored.");
        File.WriteAllText(path, """{"left-brow":null,"right-brow":{"Enabled":true,"Gain":125}}""");
        restored = HubTrackingFiltersPreference.Load(folder);
        Check(restored.Rules.Count == 1 && restored.Get(VrchatTrackingFilterTargets.RightBrow).Gain == 125,
            "Null rules are ignored while valid rules persist.");
        File.WriteAllText(path, "{");
        Check(HubTrackingFiltersPreference.Load(folder).Rules.Count == 0, "Malformed preferences default to no filters.");
        HubTrackingFiltersPreference.Save(empty, folder);
        Check(Directory.GetFiles(folder).Length == 1 && HubTrackingFiltersPreference.Load(folder).Rules.Count == 0,
            "Reset replaces the saved profile and cleans up temporary files.");
    }
    finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
}

async Task CheckNativeFace()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var output = new VrchatFaceOutput((IPEndPoint)receiver.Client.LocalEndPoint!,
        new Dictionary<string, string>(), nativeFace: true);
    output.Send(brows);
    byte[] packet = (await receiver.ReceiveAsync(timeout.Token)).Buffer;
    int blob = Array.IndexOf(packet, (byte)',') + 8;
    Check(packet[blob + 23] == (byte)(.525f * 255) && packet[blob + 22] == (byte)(.22f * 255),
        "Native face blobs receive independent brows in their existing wire order.");
    Check(packet[blob + 9] == (byte)(.5f * 255), "Native face blobs keep the stock blink when only brow filters are active.");
}

void CheckCameraHandover()
{
    var clock = new ManualTime();
    var smoothing = new VrchatTrackingFilters(clock);
    var rule = new VrchatTrackingFilterRule(Enabled: true, Smoothing: 500);
    var settings = smoothSettings.With("pupils", rule).With("tongue", rule)
        .With("JawOpen", rule).With("MouthClosed", rule);
    var camera = new VrchatExpressionSources(0, true, true, true);
    var input = new Dictionary<string, float>
    {
        ["EyeLeftPupil"] = .9f, ["EyeRightPupil"] = .9f, ["BrowInnerUpLeft"] = 0,
        ["TongueOut"] = 0, ["JawOpen"] = 0, ["MouthClosed"] = 0
    };
    smoothing.Apply(input, settings, camera);
    clock.Advance(.02);
    input["EyeLeftPupil"] = input["EyeRightPupil"] = .5f;
    input["BrowInnerUpLeft"] = input["TongueOut"] = input["JawOpen"] = input["MouthClosed"] = .8f;
    var fallback = smoothing.Apply(input, settings, camera with { LeftPupil = false });
    Check(fallback["EyeLeftPupil"] == .5f && fallback["EyeRightPupil"] is > .5f and < .9f,
        "One pupil falls back immediately while the other keeps smoothing.");
    Check(fallback["BrowInnerUpLeft"] is > 0 and < .8f && fallback["TongueOut"] is > 0 and < .8f,
        "A pupil dropout preserves brow and tongue history.");
    clock.Advance(.02);
    var native = smoothing.Apply(input, settings, default);
    Check(native["EyeRightPupil"] == .5f && native["TongueOut"] == .8f && native["JawOpen"] == .8f &&
        native["MouthClosed"] == .8f && native["BrowInnerUpLeft"] is > 0 and < .8f,
        "Simultaneous camera losses reset all affected channels and preserve brow history.");
}

async Task CheckExpressionSources()
{
    using var steamReservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var tongueReservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    int steamPort = ((IPEndPoint)steamReservation.Client.LocalEndPoint!).Port;
    int tonguePort = ((IPEndPoint)tongueReservation.Client.LocalEndPoint!).Port;
    steamReservation.Dispose();
    tongueReservation.Dispose();
    long now = 1000;
    using var source = new VrchatFaceSource(true, "Unused", new(steamPort, 0, tonguePort, 0, null), () => now,
        loadPreferences: false, enableGaze: false, enablePupils: false);
    using var sender = new UdpClient(AddressFamily.InterNetwork);
    sender.Send(Osc("/sl/xrfb/facec/LowerFace", 1), new IPEndPoint(IPAddress.Loopback, steamPort));
    sender.Send(Osc("/sl/xrfb/facew/TongueOut", .35f), new IPEndPoint(IPAddress.Loopback, steamPort));
    async Task WaitForTongue(float expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        while (source.Read().GetValueOrDefault("TongueOut") != expected)
            await Task.Delay(5, timeout.Token);
    }
    await WaitForTongue(.35f);
    var nativeSources = source.ExpressionSources;
    byte[] camera = new byte[56];
    "QPTO"u8.CopyTo(camera);
    camera[4] = camera[5] = 1;
    BinaryPrimitives.WriteSingleLittleEndian(camera.AsSpan(8), .72f);
    sender.Send(camera, new IPEndPoint(IPAddress.Loopback, tonguePort));
    await WaitForTongue(.72f);
    var cameraSources = source.ExpressionSources;
    Check(!nativeSources.Tongue && cameraSources == (nativeSources with { Tongue = true }),
        "A real camera takeover changes only the tongue source.");
    Check(source.Read()["TongueOut"] == .72f && source.ExpressionSources == cameraSources, "Stable samples keep the same sources.");
    now += 301;
    await WaitForTongue(.35f);
    Check(source.ExpressionSources == nativeSources, "Camera expiry returns to native output.");
}

static byte[] Osc(string address, float value)
{
    int size = (address.Length + 4) & ~3;
    byte[] packet = new byte[size + 8];
    Encoding.ASCII.GetBytes(address, packet);
    ",f"u8.CopyTo(packet.AsSpan(size));
    BinaryPrimitives.WriteSingleBigEndian(packet.AsSpan(size + 4), value);
    return packet;
}

async Task CheckSession()
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    using var receiver = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var endpoint = (IPEndPoint)receiver.Client.LocalEndPoint!;
    const string address = "/avatar/parameters/v2/BrowInnerUpLeft";
    VrchatOscTarget target = new(endpoint, new Dictionary<string, string> { [address] = "f" }) { AvatarId = "a" };
    var current = new FixtureFrame(Frame(0, 0), true);
    var sampled = current;
    int changeAvatar = 0;
    Task<VrchatOscTarget?> Refresh(VrchatOscTarget _, CancellationToken token)
    {
        if (Interlocked.Exchange(ref changeAvatar, 0) != 0)
        {
            target = target with { AvatarId = "b" };
            current = new(Frame(.23f, 0), current.LeftPupil);
        }
        return Task.FromResult<VrchatOscTarget?>(target);
    }
    var session = new VrchatFaceSession(() => (sampled = Volatile.Read(ref current)).Values,
        new MemoryStream(), _ => { }, _ => Task.FromResult<VrchatOscTarget?>(target), Refresh,
        TimeSpan.FromSeconds(2), expressionSources: () => new(0, false, sampled.LeftPupil, false));
    session.UpdateTrackingFilters(smoothSettings);
    async Task<float> Next(Func<float, bool> accept)
    {
        while (true)
        {
            byte[] packet = (await receiver.ReceiveAsync(timeout.Token)).Buffer;
            string actual = Encoding.ASCII.GetString(packet, 0, Array.IndexOf(packet, (byte)0));
            if (actual != address) continue;
            float value = BinaryPrimitives.ReadSingleBigEndian(packet.AsSpan(^4));
            if (accept(value)) return value;
        }
    }
    try
    {
        await Next(value => value == 0);
        Volatile.Write(ref current, new(Frame(.8f, 0), true));
        Check(await Next(value => value > 0) < .8f, "The running Direct session smooths real OSC writes.");
        Volatile.Write(ref current, new(new Dictionary<string, float>(), false));
        await Next(value => value == 0);
        Volatile.Write(ref current, new(Frame(.7f, 0), true));
        Check(await Next(value => value > 0) == .7f, "First OSC write after source loss is the recovered value.");
        Volatile.Write(ref current, new(Frame(.3f, 0), false));
        Check(await Next(value => value < .7f) > .3f, "Losing a camera pupil preserves the active brow filter.");
        Volatile.Write(ref changeAvatar, 1);
        await session.RequestRefreshAsync(timeout.Token);
        Check(await Next(value => value < .3f) == .23f, "A changed avatar starts with fresh filter history.");
        session.UpdateTrackingFilters(browSettings);
        Check(Close(await Next(value => value > .3f), .345f), "Live edits reach the active OSC writer.");
    }
    finally { await session.StopAsync(); }
    Check(await Next(value => value == 0) == 0, "Stopping still releases the avatar output to neutral.");
}

static Dictionary<string, float> Frame(float left, float right) => new()
{
    ["BrowInnerUpLeft"] = left, ["BrowInnerUpRight"] = right,
    ["BrowOuterUpLeft"] = .30f, ["BrowOuterUpRight"] = .28f,
    ["EyeLeftOpenness"] = .50f, ["EyeRightOpenness"] = 1,
    ["EyeLeftX"] = .31f, ["EyeLeftDirectionX"] = -.29f,
};

static bool Close(float value, float expected) => Math.Abs(value - expected) < .00001f;

void Check(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException(description);
    checks++;
}

sealed class ManualTime : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => 1_000_000;
    public override long GetTimestamp() => _ticks;
    internal void Advance(double seconds) => _ticks += (long)(seconds * TimestampFrequency);
}

sealed record FixtureFrame(IReadOnlyDictionary<string, float> Values, bool LeftPupil);
