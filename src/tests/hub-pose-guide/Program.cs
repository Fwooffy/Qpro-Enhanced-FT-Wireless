using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text.Json;
using QproFaceTracking.Hub;

internal static class PoseGuideTests
{
    private const string Front = "0123456789abcdef01234567.jpg";
    private const string Side = "76543210fedcba9876543210.jpg";
    private static int checks;

    [STAThread]
    private static void Main()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        var root = Directory.CreateTempSubdirectory("qpro-pose-guide-");
        try
        {
            using (var missing = Open(root.FullName))
            {
                Check(Find<PictureBox>(missing, "Pose example").Image is null &&
                      Find<Label>(missing, "Pose name").Text.Contains("unavailable"), "Missing catalog failed silently.");
            }
            string directory = root.CreateSubdirectory("calibration-poses").FullName;
            string index = Path.Combine(directory, "index.json");
            File.WriteAllText(index, "{");
            using (var malformed = Open(root.FullName))
                Check(Find<PictureBox>(malformed, "Pose example").Image is null, "Malformed catalog displayed an image.");
            WriteFixture(directory);
            TestNavigation(root.FullName);
            Console.WriteLine($"PASS {checks} pose guide checks with synthetic JPEGs and an offline Hub.");
        }
        finally { root.Delete(recursive: true); }
    }

    private static void TestNavigation(string root)
    {
        using var form = Open(root);
        var picture = Find<PictureBox>(form, "Pose example");
        var previous = Find<Button>(form, "Previous pose");
        var next = Find<Button>(form, "Next pose");
        var progress = Find<Label>(form, "Pose progress");
        var title = Find<Label>(form, "Pose name");
        var cue = Find<Label>(form, "Pose instruction");
        var view = Find<Label>(form, "Pose view");
        var mode = Find<ComboBox>(form, "Pose set");
        Check(mode.Items.Count == 3 && mode.SelectedIndex == 0 && title.Text == "Front" &&
              progress.Text.Contains("1 of 2") && view.Text.Contains("Mirrored") && cue.Text == "Relax your jaw.",
              "Quick refinement did not start with the indexed front-view instruction.");
        Check(!previous.Enabled && next.Enabled && next.TabStop && previous.TabStop, "Unexpected initial navigation state.");
        Check(picture.Image is Bitmap { Width: 640, Height: 420 } && picture.SizeMode == PictureBoxSizeMode.Zoom,
              "The horizontal image is missing or stretched.");
        var first = picture.Image!;
        using (File.Open(Path.Combine(root, "calibration-poses", Front), FileMode.Open, FileAccess.Read, FileShare.None)) { }
        next.PerformClick();
        Check(previous.Enabled && !next.Enabled && title.Text == "Curl" && view.Text.Contains("Side view") &&
              progress.Text.Contains("2 of 2") && picture.Image is not null, "Last quick pose or side-view label is wrong.");
        CheckDisposed(first);
        previous.PerformClick();
        Check(title.Text == "Front" && !previous.Enabled, "Previous did not restore the first pose.");
        mode.SelectedIndex = 1;
        Check(view.Text.Contains("Three-quarter") && title.Text.StartsWith("Focused") &&
              !previous.Enabled && !next.Enabled && progress.Text.Contains("1 of 1"),
              "Focused selector did not use the arc catalog or reset progress.");
        foreach (int width in new[] { 1280, 780, 640, 1280 })
        {
            form.Size = new Size(width, 880);
            Pump(form);
            var guide = Find<TableLayoutPanel>(form, "Pose guide");
            var bounds = guide.RectangleToScreen(guide.ClientRectangle);
            foreach (Control child in new Control[] { progress, title, cue, picture, mode, previous, next, view })
            {
                var rect = child.RectangleToScreen(child.ClientRectangle);
                Check(rect.Width > 0 && rect.Height > 0 && bounds.Contains(rect),
                    $"Clipped {child.AccessibleName} at {width} px. Guide {bounds}, control {rect}.");
            }
            Check(!picture.RectangleToScreen(picture.ClientRectangle).IntersectsWith(title.RectangleToScreen(title.ClientRectangle)),
                $"Image overlaps title at {width} px.");
        }
        mode.SelectedIndex = 2;
        foreach (string problem in new[] { "unsafe path", "missing metadata", "wrong digest", "missing file", "wrong image format" })
        {
            Check(picture.Image is null && title.Text.Contains("unavailable") && view.Text == "",
                  $"A {problem} left the previous pose on screen.");
            Check(next.Enabled, "A bad entry blocked navigation to the rest of the catalog.");
            next.PerformClick();
        }
        Check(picture.Image is not null && title.Text == "Front" && !next.Enabled, "A valid entry after damaged entries was lost.");
        var last = picture.Image!;
        form.Dispose();
        CheckDisposed(last);
    }

    private static HubForm Open(string root)
    {
        var form = new HubForm(root, rememberLaunch: false, previewOnly: true)
        {
            StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000),
            ShowInTaskbar = false, Opacity = 0, MinimumSize = Size.Empty, Size = new Size(1280, 900),
        };
        form.Show();
        Pump(form);
        Check(!Find<TableLayoutPanel>(form, "Pose guide").HasChildren, "Pose controls loaded at startup.");
        Children(form).OfType<Button>().Single(b => b.Text == "Personalize" && Equals(b.Tag, "workflow-tab")).PerformClick();
        Pump(form);
        return form;
    }

    private static void Pump(HubForm form)
    {
        Application.DoEvents();
        form.FlushPreviewLayout();
        Application.DoEvents();
    }

    private static void WriteFixture(string directory)
    {
        string Write(string name, Color color, ImageFormat format)
        {
            using var bitmap = new Bitmap(640, 420);
            using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(color);
            string path = Path.Combine(directory, name);
            bitmap.Save(path, format);
            return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        }
        const string BadHash = "000000000000000000000000.jpg";
        const string Missing = "111111111111111111111111.jpg";
        const string WrongFormat = "222222222222222222222222.jpg";
        const string Unsafe = "../0123456789abcdef01234567.jpg";
        var imageSha256 = new Dictionary<string, string>
        {
            [Front] = Write(Front, Color.Teal, ImageFormat.Jpeg),
            [Side] = Write(Side, Color.Gold, ImageFormat.Jpeg),
            [Unsafe] = Write(Unsafe, Color.Red, ImageFormat.Jpeg),
            [Missing] = new string('0', 64),
            [WrongFormat] = Write(WrongFormat, Color.Blue, ImageFormat.Png),
        };
        Write(BadHash, Color.Red, ImageFormat.Jpeg);
        imageSha256[BadHash] = imageSha256[Front];
        object Pose(string name, string view, string instruction = "Relax your jaw.") =>
            new { name, view, instruction, minimumCaptures = 4, recommendedCaptures = 6 };
        var fixture = new
        {
            schemaVersion = 1, imageSha256,
            catalogs = new { quick = new[] { "front", "curl" }, arc = new[] { "up" },
                full = new[] { "unsafePath", "sparse", "bad", "missing", "png", "front" } },
            poses = new { front = Front, curl = Side, up = Front, unsafePath = Unsafe, bad = BadHash, missing = Missing, png = WrongFormat },
            poseMetadata = new
            {
                front = Pose("Front", "front"), curl = Pose("Curl", "side"),
                up = Pose("Focused tongue up", "three-quarter", "Point the tip upward as far as you comfortably can. Keep both sides visible while you hold this position."),
                unsafePath = Pose("Outside", "front"), bad = Pose("Bad hash", "front"),
                missing = Pose("Missing", "front"), png = Pose("PNG", "front"),
            },
        };
        File.WriteAllText(Path.Combine(directory, "index.json"), JsonSerializer.Serialize(fixture));
    }

    private static IEnumerable<Control> Children(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var nested in Children(child)) yield return nested;
        }
    }

    private static T Find<T>(Control parent, string name) where T : Control =>
        Children(parent).OfType<T>().Single(c => c.AccessibleName == name);

    private static void CheckDisposed(Image image)
    {
        try { _ = image.Width; }
        catch (ArgumentException) { checks++; return; }
        throw new InvalidOperationException("The previous image was not disposed.");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        checks++;
    }
}
