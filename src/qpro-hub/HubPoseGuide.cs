using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QproFaceTracking.Hub;

internal sealed partial class HubForm
{
    private Control BuildPoseGuide()
    {
        var card = Card();
        card.AccessibleName = "Pose guide";
        card.Margin = new Padding(0, 0, 0, 12);
        card.Padding = new Padding(16);
        card.VisibleChanged += OpenGuide;
        return card;

        void OpenGuide(object? sender, EventArgs args)
        {
            if (!card.Visible || !Visible || Disposing) return;
            card.VisibleChanged -= OpenGuide;
            card.SuspendLayout();
            try { PopulatePoseGuide(card, Path.Combine(_root, "calibration-poses")); }
            finally { card.ResumeLayout(true); }
        }
    }

    private static void PopulatePoseGuide(TableLayoutPanel card, string directory)
    {
        int Px(int logical) => card.LogicalToDeviceUnits(logical);
        var picture = new PictureBox
        {
            AccessibleName = "Pose example", SizeMode = PictureBoxSizeMode.Zoom, BackColor = Inset,
            Size = new Size(Px(280), Px(184)), Anchor = AnchorStyles.None, TabStop = false,
        };
        Bitmap? displayed = null;
        picture.Disposed += (_, _) => displayed?.Dispose();
        var detail = new BufferedTableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
            ColumnCount = 2, RowCount = 4, Margin = Padding.Empty,
        };
        detail.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        detail.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        detail.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        detail.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var progress = new Label
        {
            AccessibleName = "Pose progress", ForeColor = Accent, AutoSize = true,
            Font = new Font(UiFontName, 10F, FontStyle.Bold), Anchor = AnchorStyles.Left, Margin = Padding.Empty,
        };
        var mode = new HubDropDown
        {
            AccessibleName = "Pose set", DropDownStyle = ComboBoxStyle.DropDownList,
            Width = Px(170), Margin = Padding.Empty, TabIndex = 0,
        };
        mode.Items.AddRange(["Quick refinement", "Focused poses", "Full dataset"]);
        ConfigureDropDown(mode);
        var title = SectionTitle("");
        title.AccessibleName = "Pose name";
        title.UseMnemonic = false;
        title.Margin = new Padding(0, Px(10), 0, Px(5));
        var instruction = Info("");
        instruction.AccessibleName = "Pose instruction";
        instruction.UseMnemonic = false;
        var caption = Info("");
        caption.AccessibleName = "Pose view";
        caption.Anchor = AnchorStyles.Left;
        caption.Margin = new Padding(0, 0, Px(8), 0);
        var buttons = new BufferedFlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty,
            WrapContents = false, Anchor = AnchorStyles.Right, TabIndex = 1,
        };
        int position = 0;
        JsonElement catalog = default;
        var previous = SecondaryButton("Previous");
        var next = SecondaryButton("Next");
        previous.Click += (_, _) => Show(position - 1);
        next.Click += (_, _) => Show(position + 1);
        previous.AccessibleName = "Previous pose";
        next.AccessibleName = "Next pose";
        previous.Margin = new Padding(0, 0, Px(8), 0);
        next.Margin = Padding.Empty;
        previous.MinimumSize = next.MinimumSize = new Size(Px(84), Px(36));
        buttons.Controls.AddRange([previous, next]);
        detail.Controls.Add(progress, 0, 0);
        detail.Controls.Add(mode, 1, 0);
        detail.Controls.Add(title, 0, 1);
        detail.SetColumnSpan(title, 2);
        detail.Controls.Add(instruction, 0, 2);
        detail.SetColumnSpan(instruction, 2);
        detail.Controls.Add(caption, 0, 3);
        detail.Controls.Add(buttons, 1, 3);
        card.ColumnCount = card.RowCount = 2;
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, Px(300)));
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        card.Controls.Add(picture, 0, 0);
        card.Controls.Add(detail, 1, 0);
        int previousWidth = 0;
        card.ClientSizeChanged += (_, _) => Fit();
        Fit();
        mode.SelectedIndexChanged += (_, _) => Show(0);
        mode.SelectedIndex = 0;

        void Fit()
        {
            int width = card.ClientSize.Width - card.Padding.Horizontal;
            if (width <= 0 || width == previousWidth) return;
            previousWidth = width;
            bool stacked = width < Px(695);
            int column = stacked ? 0 : Px(300);
            card.SuspendLayout();
            try
            {
                card.ColumnStyles[0].Width = column;
                card.SetRow(detail, stacked ? 1 : 0);
                card.SetColumn(picture, stacked ? 1 : 0);
                picture.Margin = stacked ? new Padding(0, 0, 0, Px(12)) : new Padding(0, 0, Px(20), 0);
                title.MaximumSize = instruction.MaximumSize = new Size(Math.Max(1, width - column), 0);
                int right = Math.Max(mode.Width, buttons.PreferredSize.Width);
                progress.MaximumSize = caption.MaximumSize = new Size(Math.Max(Px(90), width - column - right - Px(8)), 0);
            }
            finally { card.ResumeLayout(true); }
        }

        void Show(int index)
        {
            picture.Image = null;
            displayed?.Dispose();
            displayed = null;
            picture.AccessibleDescription = null;
            progress.Text = "Pose guide";
            caption.Text = "";
            position = index;
            int count = 0;
            try
            {
                if (catalog.ValueKind == JsonValueKind.Undefined)
                {
                    using var document = JsonDocument.Parse(ReadPoseFile(directory, "index.json"));
                    if (document.RootElement.GetProperty("schemaVersion").GetInt32() != 1)
                        throw new InvalidDataException();
                    catalog = document.RootElement.Clone();
                }
                string set = mode.SelectedIndex switch { 0 => "quick", 1 => "arc", _ => "full" };
                var poses = catalog.GetProperty("catalogs").GetProperty(set);
                count = poses.GetArrayLength();
                if (index < 0 || index >= count) throw new InvalidDataException();
                progress.Text = $"Pose guide  ·  {index + 1} of {count}";
                string key = poses[index].GetString() ?? throw new InvalidDataException();
                var pose = catalog.GetProperty("poseMetadata").GetProperty(key);
                var name = pose.GetProperty("name").GetString();
                var cue = pose.GetProperty("instruction").GetString();
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(cue)) throw new InvalidDataException();
                string view = pose.GetProperty("view").GetString() switch
                {
                    "front" => "Mirrored view",
                    "three-quarter" => "Three-quarter view",
                    "side" => "Side view",
                    _ => throw new InvalidDataException(),
                };
                int minimum = pose.GetProperty("minimumCaptures").GetInt32();
                int goal = pose.GetProperty("recommendedCaptures").GetInt32();
                if (minimum < 1 || goal < minimum) throw new InvalidDataException();
                displayed = ReadPoseImage(directory, catalog, key);
                picture.Image = displayed;
                picture.AccessibleDescription = $"{name}. {view}.";
                title.Text = name;
                instruction.Text = cue;
                caption.Text = $"{view}  ·  {minimum} minimum, {goal} recommended";
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException
                or System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
            {
                title.Text = "Pose example unavailable";
                instruction.Text = "The pose files are missing or damaged. Re-extract the complete Companion ZIP to restore them.";
            }
            // Keep the focused button enabled across intermediate poses so
            // repeated Space or Enter presses stay inside the guide.
            previous.Enabled = index > 0;
            next.Enabled = index + 1 < count;
        }
    }

    private static byte[] ReadPoseFile(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        if (((File.GetAttributes(directory) | File.GetAttributes(path)) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException();
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > 2_097_152) throw new InvalidDataException();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static Bitmap ReadPoseImage(string directory, JsonElement catalog, string key)
    {
        string file = catalog.GetProperty("poses").GetProperty(key).GetString() ?? "";
        if (!Regex.IsMatch(file, @"\A[0-9a-f]{24}\.jpg\z")) throw new InvalidDataException();
        string? expected = catalog.GetProperty("imageSha256").GetProperty(file).GetString();
        var bytes = ReadPoseFile(directory, file);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        using var stream = new MemoryStream(bytes, writable: false);
        using var image = Image.FromStream(stream);
        if (image.RawFormat.Guid != ImageFormat.Jpeg.Guid || image.Width != 640 || image.Height != 420)
            throw new InvalidDataException();
        // Detach the displayed bitmap from the decoder and its backing stream.
        return new Bitmap(image);
    }
}
