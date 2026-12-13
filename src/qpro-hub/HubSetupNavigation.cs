using System.Drawing;

namespace QproFaceTracking.Hub;

internal sealed partial class HubForm
{
    private Action<int>? _selectSetupStep;
    private Action<string, bool>? _selectSetupScreen;
    private Action? _fitSetupNavigationDpi;
    // Preserve the original card identifiers for existing preview callers:
    // 0 VRChat, 1 headset, 2 runtime; new screens are 3 welcome, 4 streaming, 5 review.
    private int _selectedSetupStep;
    private bool _setupCameraExtras;

    internal void SelectSetupStepForPreview(int step)
    {
        if (_previewOnly && !IsDisposed && !Disposing)
            _selectSetupScreen?.Invoke(step switch { 1 => "headset", 2 => "runtime", _ => "vrchat" }, step is 1 or 2);
    }

    internal void SelectSetupScreenForPreview(string screen, bool cameraExtras = false)
    {
        if (_previewOnly && !IsDisposed && !Disposing)
            _selectSetupScreen?.Invoke(screen, cameraExtras);
    }

    private Control BuildGuidedSetupWorkspace(Panel page, Control[] suppliedCards, Action openFacialTracking)
    {
        foreach (var action in new[] { _reconnectUsbButton, _connectWirelessButton, _enableWirelessButton,
            _pairWirelessButton, _disableWirelessButton, _forgetUsbButton })
            action.VisualStyle = HubButtonStyle.Secondary;
        _reconnectUsbButton.Text = "Check USB connection";
        _reconnectUsbButton.AccessibleName = "Check USB connection";

        var welcome = Card();
        welcome.ColumnCount = 1;
        void WelcomeRow(Control control, int row)
        {
            welcome.RowCount = row + 1;
            welcome.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            welcome.Controls.Add(control, 0, row);
        }
        welcome.Padding = new Padding(22, 14, 22, 18);
        Label GoalDescription(RadioButton choice, string text)
        {
            var description = Info(text);
            description.Margin = new Padding(23, 2, 0, 10);
            description.Cursor = Cursors.Hand;
            choice.AccessibleDescription = text;
            description.Click += (_, _) =>
            {
                choice.Checked = true;
                choice.Focus();
            };
            return description;
        }
        RadioButton GoalChoice(string text, bool selected) => new()
        {
            Text = text, AccessibleName = "Setup goal: " + text, AutoSize = true,
            ForeColor = TextPrimary, Checked = selected, Dock = DockStyle.Top,
            Margin = new Padding(0, 10, 0, 4), Padding = new Padding(0, 3, 0, 3),
            Font = new Font(UiFontName, 12F, FontStyle.Bold),
        };
        var native = GoalChoice("Native face and eyes", true);
        var extras = GoalChoice("Native + extra tracking", false);
        WelcomeRow(native, 0);
        WelcomeRow(GoalDescription(native, "Use Virtual Desktop or Steam Link to send expressions to VRChat. No root, ADB or extra PC runtime required."), 1);
        WelcomeRow(new BufferedPanel { Height = 1, Dock = DockStyle.Top, BackColor = Border,
            Margin = new Padding(0, 8, 0, 8), TabStop = false }, 2);
        WelcomeRow(extras, 3);
        WelcomeRow(GoalDescription(extras, "Add tongue tracking and pupil dilation. You’ll need a rooted Quest Pro, a USB or Wi-Fi connection and the PC runtime."), 4);

        var review = Card();
        review.ColumnCount = 1;
        void ReviewRow(Control control, int row)
        {
            review.RowCount = row + 1;
            review.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            review.Controls.Add(control, 0, row);
        }
        ReviewRow(SectionTitle("Connection summary"), 0);
        ReviewRow(Info("Check the statuses below, then test a blink and smile on your VRChat avatar."), 1);
        var goalSummary = Info("");
        goalSummary.AccessibleName = "Setup goal summary";
        ReviewRow(goalSummary, 2);
        var sourceSummary = Info("");
        sourceSummary.AccessibleName = "Setup streaming app summary";
        void UpdateSourceSummary() => sourceSummary.Text = "Streaming app: " + _trackingSourceSetup.Text;
        _trackingSourceSetup.SelectedIndexChanged += (_, _) => UpdateSourceSummary();
        UpdateSourceSummary();
        ReviewRow(sourceSummary, 3);
        var summarySources = new[]
        {
            ("VRChat output", _directVrchatStatus), ("SteamVR", _steamStatus),
            ("Headset for extras", _usbStatus), ("PC runtime for extras", _runtimeStatus),
        };
        var refreshReview = new List<Action>();
        for (var index = 0; index < summarySources.Length; index++)
        {
            var (name, source) = summarySources[index];
            var extrasOnly = index >= 2;
            var mirror = Info("");
            mirror.AccessibleName = "Setup review: " + name;
            void UpdateMirror()
            {
                if (extrasOnly && !_setupCameraExtras)
                {
                    mirror.Text = name + ": Not needed for your selected setup.";
                    mirror.ForeColor = Muted;
                    mirror.AccessibleDescription = mirror.Text;
                    return;
                }
                mirror.Text = name + ": " + source.Text;
                mirror.ForeColor = source.ForeColor;
                mirror.AccessibleDescription = source.AccessibleDescription ?? source.Text;
            }
            source.TextChanged += (_, _) => UpdateMirror();
            source.ForeColorChanged += (_, _) => UpdateMirror();
            refreshReview.Add(UpdateMirror);
            UpdateMirror();
            ReviewRow(mirror, index + 4);
        }
        var reviewHint = Info("");
        reviewHint.AccessibleName = "Next step after setup";
        ReviewRow(reviewHint, 8);

        Control[] cards = [suppliedCards[0], suppliedCards[1], suppliedCards[2], welcome, suppliedCards[3], review];
        string[] titles = ["Connect to VRChat", "Connect your Quest Pro", "Prepare extra tracking", "Choose your tracking", "Connect your streaming app", "Review your setup"];
        int[] Path() => _setupCameraExtras ? [3, 4, 1, 2, 0, 5] : [3, 4, 0, 5];
        var workspace = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, RowCount = 4, Margin = new Padding(0, 0, 0, 14),
        };
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var row = 0; row < 4; row++) workspace.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        workspace.Controls.Add(_setupProgressContainer, 0, 0);

        var steps = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = false, ColumnCount = 1, RowCount = 2,
            Margin = new Padding(0, 0, 0, 10),
        };
        steps.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        steps.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        steps.RowStyles.Add(new RowStyle(SizeType.Absolute, 5));
        var currentStep = new Label { Dock = DockStyle.Fill, AutoSize = false, ForeColor = TextPrimary,
            Font = new Font(UiFontName, 12F, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft,
            Margin = Padding.Empty, AccessibleName = "Current setup step" };
        steps.Controls.Add(currentStep, 0, 0);
        var progressTrack = new BufferedTableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 6,
            RowCount = 1, Margin = Padding.Empty, AccessibleName = "Setup step progress" };
        var positions = new Panel[6];
        for (var index = 0; index < positions.Length; index++)
        {
            progressTrack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F / positions.Length));
            positions[index] = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Raised,
                Margin = new Padding(index == 0 ? 0 : 3, 0, 0, 0) };
            progressTrack.Controls.Add(positions[index], index, 0);
        }
        steps.Controls.Add(progressTrack, 0, 1);
        workspace.Controls.Add(steps, 0, 1);

        var body = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, RowCount = cards.Length, Margin = Padding.Empty,
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var index = 0; index < cards.Length; index++)
        {
            body.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            cards[index].Margin = Padding.Empty;
            cards[index].Visible = false;
            body.Controls.Add(cards[index], 0, index);
        }
        workspace.Controls.Add(body, 0, 2);
        var actions = new BufferedFlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = new Padding(0, 10, 0, 0) };
        var back = SecondaryButton("Back");
        back.AccessibleName = "Previous setup step";
        back.Click += (_, _) =>
        {
            var path = Path();
            var position = Array.IndexOf(path, _selectedSetupStep);
            _selectSetupStep?.Invoke(path[Math.Max(0, position - 1)]);
        };
        var next = ActionButton("Continue", (_, _) =>
        {
            var path = Path();
            var position = Array.IndexOf(path, _selectedSetupStep);
            if (position == path.Length - 1) openFacialTracking();
            else _selectSetupStep?.Invoke(path[position + 1]);
        });
        next.AccessibleName = "Continue setup";
        next.VisualStyle = HubButtonStyle.Primary;
        var skipExtras = SecondaryButton("Skip camera extras");
        skipExtras.Enabled = true;
        skipExtras.AccessibleName = "Skip camera extras";
        skipExtras.AccessibleDescription = "Continue to VRChat using native face and eyes, without root, ADB or a Python runtime. This changes only the setup path.";
        skipExtras.Click += (_, _) =>
        {
            native.Checked = true;
            _selectSetupStep?.Invoke(0);
        };
        foreach (var action in new[] { back, next, skipExtras })
        {
            action.AutoSize = true;
            action.Dock = DockStyle.None;
            action.Margin = new Padding(0, 0, 8, 8);
            actions.Controls.Add(action);
        }
        workspace.Controls.Add(actions, 0, 3);
        _fitSetupNavigationDpi = () =>
            steps.Height = Math.Max((int)Math.Ceiling(40 * DeviceDpi / 96F), currentStep.Font.Height + (int)Math.Ceiling(14 * DeviceDpi / 96F));
        _fitSetupNavigationDpi();

        _selectSetupStep = requested =>
        {
            if (requested is 1 or 2 && !_setupCameraExtras) extras.Checked = true;
            var path = Path();
            _selectedSetupStep = path.Contains(requested) ? requested : 3;
            var position = Array.IndexOf(path, _selectedSetupStep);
            body.SuspendLayout();
            progressTrack.SuspendLayout();
            try
            {
                for (var index = 0; index < cards.Length; index++) cards[index].Visible = index == _selectedSetupStep;
                for (var index = 0; index < positions.Length; index++)
                {
                    bool shown = index < path.Length;
                    positions[index].Visible = shown;
                    progressTrack.ColumnStyles[index].Width = shown ? 100F / path.Length : 0;
                    positions[index].BackColor = index < position ? Selected : index == position ? Accent : Raised;
                    positions[index].AccessibleName = shown ? $"Step {index + 1}: {titles[path[index]]}" : "Unused setup position";
                    positions[index].AccessibleDescription = index == position ? "Current setup step." : "Setup step.";
                }
                currentStep.Text = $"Step {position + 1} of {path.Length} · {titles[_selectedSetupStep]}";
                currentStep.AccessibleDescription = "Current navigation step; connection readiness is shown in its status message.";
                goalSummary.Text = _setupCameraExtras ? "Native face and eyes with optional tracking extras."
                    : "Face and eye tracking from your streaming app.";
                reviewHint.Text = _setupCameraExtras
                    ? "Choose your extras on Facial tracking, then press Start tracking."
                    : "Native tracking runs through your selected output. You can add camera features later in First-time setup.";
                foreach (var refresh in refreshReview) refresh();
                back.Enabled = position > 0;
                next.Text = _selectedSetupStep == 5 ? "Open facial tracking" : _selectedSetupStep == 3 ? "Set up selected tracking" : "Continue";
                skipExtras.Visible = _setupCameraExtras && _selectedSetupStep is 1 or 2;
            }
            finally { progressTrack.ResumeLayout(true); body.ResumeLayout(true); }
            page.AutoScrollPosition = Point.Empty;
        };
        extras.CheckedChanged += (_, _) =>
        {
            _setupCameraExtras = extras.Checked;
            _selectSetupStep?.Invoke(_selectedSetupStep is 1 or 2 && !_setupCameraExtras ? 0 : _selectedSetupStep);
        };
        _selectSetupScreen = (name, cameraExtras) =>
        {
            var target = name.ToLowerInvariant() switch
            {
                "welcome" => 3, "streaming" => 4, "headset" => 1, "runtime" => 2, "vrchat" => 0, "review" => 5,
                _ => throw new ArgumentException("Unknown setup screen: " + name, nameof(name)),
            };
            extras.Checked = cameraExtras || target is 1 or 2;
            native.Checked = !extras.Checked;
            _selectSetupStep(target);
        };
        _selectSetupStep(3);
        return workspace;
    }

    private static Label MirrorStatus(Label source, Label? mirror = null, string? accessibleName = null)
    {
        mirror ??= new Label { AutoSize = true, Margin = Padding.Empty };
        void UpdateText()
        {
            mirror.Text = source.Text;
            if (accessibleName is not null) mirror.AccessibleDescription = source.Text.TrimStart('○', '●', ' ');
        }
        mirror.AccessibleName = accessibleName;
        UpdateText();
        mirror.ForeColor = source.ForeColor;
        source.TextChanged += (_, _) => UpdateText();
        source.ForeColorChanged += (_, _) => mirror.ForeColor = source.ForeColor;
        return mirror;
    }
}
