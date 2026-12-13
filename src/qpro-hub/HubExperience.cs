using System.Diagnostics;

namespace QproFaceTracking.Hub;

internal sealed partial class HubForm
{
    private const string VrchatOscGuidance = "Enable face and eye sharing in your streaming app. In VRChat, open the Action Menu and turn on OSC to test your avatar.";
    private readonly Label _actionTitle = SectionTitle("Nothing running yet");
    private readonly Label _actionDetail = Info("Setup and tracking results appear here. Your full Activity log stays below.");
    private readonly Label _actionNext = Info("Next, see VRChat output in First-time setup. Use Facial tracking to choose optional face features.");
    private readonly Label _compatibilityIdentity = Info("Headset not checked. An ADB connection alone does not verify a Quest Pro or its firmware.");
    private readonly Label _compatibilitySummary = Info("Feature support has not been checked.");
    private readonly Label _compatibilityGaze = Info("Independent gaze: not checked");
    private readonly Label _compatibilityCameras = Info("Camera tracking: not checked");
    private readonly Label _compatibilityHands = Info("Hands + controllers: run the separate version check before use");
    private readonly Label _compatibilityNext = Info("Install the PC runtime, connect the headset, then check compatibility. This check does not change headset tracking.");
    private DarkButton? _checkCompatibility;
    private bool _compatibilityChecking;
    private string _compatibilityDiagnostic = "Headset compatibility has not been checked.";
    private bool _cameraInputReady;

    private async Task<string?> QuestIdentityProblemAsync()
    {
        var adb = FindAdb();
        if (adb is null) return "Android tools are missing; extract the complete release ZIP.";
        var target = GetConfiguredAdbTarget();
        var prefix = string.IsNullOrWhiteSpace(target) ? Array.Empty<string>() : new[] { "-s", target };
        var model = await RunAdbProbeAsync(adb, prefix.Concat(["shell", "getprop", "ro.product.model"]));
        var product = await RunAdbProbeAsync(adb, prefix.Concat(["shell", "getprop", "ro.product.device"]));
        if (!model.Completed || model.ExitCode != 0 || !product.Completed || product.ExitCode != 0)
            return "Headset identity could not be read. Keep it awake, reconnect ADB and retry.";
        return model.Output.Trim().Equals("Quest Pro", StringComparison.OrdinalIgnoreCase) ||
            product.Output.Trim().Equals("seacliff", StringComparison.OrdinalIgnoreCase)
            ? null : "This device was not identified as a Meta Quest Pro. Other Quest headsets are not supported by Qpro's camera and engine features.";
    }

    private void UpdateSessionReadiness()
    {
        if (_stopping || _closingInProgress || _gazeRecoveryRunning
            || (_gazeFailureHandled && !_gazeRecoveryConfirmed)) return;
        var cameras = _tongue.Checked || _pupil.Checked;
        if (cameras && _trackingHealth.CameraState is TrackingSignalState.Error or TrackingSignalState.Stopped) return;
        var missing = new List<string>();
        if (cameras && !_cameraInputReady) missing.Add(_trackingHealth.CameraState == TrackingSignalState.Stale ? "fresh camera frames" : "camera frames");
        if (!_controllerInputStopped && _hybridHands.Checked && !_handsReady) missing.Add("optical fingers");
        if (!_controllerInputStopped && _controllerTouchpad.Checked && !_touchpadReady) missing.Add("thumb-rest input");
        _runStatus.Text = missing.Count > 0 ? "● Waiting for " + string.Join(" and ", missing) + "…"
            : cameras ? "● Camera input received" : "● Selected tracking features active";
        _runStatus.ForeColor = missing.Count > 0 ? Warning : Good;
        if (ControllerCleanupUnconfirmed)
        {
            _runStatus.Text += " · controller cleanup needs attention";
            _runStatus.ForeColor = Warning;
        }
        else if (_controllerInputStopped) _runStatus.Text += " · controller input off";
        if (_gazeFailureHandled && _gazeRecoveryConfirmed) _runStatus.Text += " · Hub gaze off";
    }

    private Control BuildFeedbackCard()
    {
        var card = Card();
        card.ColumnCount = 1;
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        card.Padding = new Padding(20, 14, 20, 12);
        var heading = new BufferedTableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2,
            Margin = new Padding(0, 0, 0, 8), Padding = Padding.Empty };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _actionTitle.Margin = Padding.Empty;
        _actionSeverity.Anchor = AnchorStyles.Right;
        _actionSeverity.Margin = new Padding(16, 0, 0, 0);
        heading.Controls.Add(_actionTitle, 0, 0);
        heading.Controls.Add(_actionSeverity, 1, 0);
        card.Controls.Add(heading);
        _actionTitle.ForeColor = Good;
        _actionDetail.ForeColor = Muted;
        _actionDetail.Margin = new Padding(0, 0, 0, 6);
        card.Controls.Add(_actionDetail);
        _actionNext.ForeColor = Accent;
        _actionNext.Margin = new Padding(0, 0, 0, 8);
        card.Controls.Add(_actionNext);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Margin = Padding.Empty };
        actions.Controls.Add(ActionButton("Copy diagnostics", (_, _) => CopyDiagnostics()));
        var restoreLegacy = ActionButton(StockRestoreTitle, async (sender, _) =>
        {
            await RestoreStockVrcftAsync();
            if (!IsDisposed && !Disposing && sender is Button button)
                button.Visible = BridgeUninstallAvailable();
        });
        restoreLegacy.AccessibleDescription = "Remove a legacy Qpro face module and recover saved source modules.";
        restoreLegacy.Visible = false;
        actions.Controls.Add(restoreLegacy);
        actions.Controls.Add(ActionButton("Save log…", (_, _) => SaveDiagnostics()));
        _activityExportHint = Info("");
        _activityExportHint.Visible = false;
        _activityExportHint.Margin = new Padding(8, 14, 12, 4);
        actions.Controls.Add(_activityExportHint);
        card.Controls.Add(actions);
        card.VisibleChanged += (_, _) =>
        {
            if (card.Visible && !_previewOnly)
                restoreLegacy.Visible = BridgeUninstallAvailable();
        };
        return card;
    }

    private Control BuildHeadsetCompatibilityCard()
    {
        var card = Card();
        card.ColumnCount = 1;
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        card.Controls.Add(SectionTitle("Headset compatibility"));
        card.Controls.Add(_compatibilityIdentity);
        card.Controls.Add(_compatibilitySummary);
        var details = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Margin = new Padding(0, 8, 0, 0), Visible = false };
        details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        details.Controls.Add(_compatibilityCameras);
        details.Controls.Add(_compatibilityGaze);
        details.Controls.Add(_compatibilityHands);
        _compatibilityNext.ForeColor = Accent;
        details.Controls.Add(_compatibilityNext);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Margin = Padding.Empty };
        _checkCompatibility = ActionButton("Check headset compatibility", async (_, _) => await CheckHeadsetCompatibilityAsync());
        actions.Controls.Add(_checkCompatibility);
        var disclosure = DisclosureButton("Show firmware details");
        disclosure.Enabled = true;
        disclosure.Click += (_, _) =>
        {
            details.Visible = !details.Visible;
            disclosure.Text = details.Visible ? "Hide firmware details" : "Show firmware details";
            disclosure.AccessibleName = disclosure.Text;
        };
        actions.Controls.Add(disclosure);
        card.Controls.Add(actions);
        card.Controls.Add(details);
        return card;
    }

    // Keep the latest result visible after a popup closes. Calls from process
    // output are marshalled to the UI thread; they never start another action.
    private void SetActionFeedback(string title, string detail, string nextStep, bool isError = false,
        ActivitySeverity? severity = null)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => SetActionFeedback(title, detail, nextStep, isError, severity)); }
            catch (InvalidOperationException) { /* Closing while output arrived. */ }
            return;
        }
        var level = severity ?? (isError ? ActivitySeverity.Error : new HubActivityClassifier().Classify(title));
        _actionSeverity.Text = ActivityName(level);
        _actionSeverity.ForeColor = ActivityColor(level);
        _actionTitle.Text = title;
        _actionTitle.ForeColor = ActivityColor(level);
        _actionDetail.ForeColor = Muted;
        if (level == ActivitySeverity.Error && (detail.Contains("Traceback (", StringComparison.Ordinal)
            || detail.Contains("CategoryInfo", StringComparison.Ordinal)
            || detail.Contains("FullyQualifiedErrorId", StringComparison.Ordinal)))
            detail = HubActionFailure.Explain(title, detail, detail).Detail;
        _actionDetail.Text = detail;
        _actionNext.Text = "Next: " + nextStep;
    }

    private string DiagnosticText()
    {
        var selection = FaceSelection();
        var outputs = new (string Name, bool Selected)[] {
            ("independent gaze", selection.Gaze),
            ("tongue", selection.Tongue), ("pupils", selection.Pupils), ("eyebrow adjustment", selection.Brows),
            ("individual cheek puff", selection.CheekPuff), ("individual cheek suck", selection.CheekSuck),
        }.Where(output => output.Selected).Select(output => output.Name).ToArray();
        var route = BackupSelected ? "VRCFaceTracking backup" : DirectSelected ? "Direct to VRChat" : "No output selected";
        var vrchatState = _directVrchatStatus.Text.TrimStart('○', '●', ' ');
        var vrchatDetail = _directVrchatStatus.AccessibleDescription;
        if (!string.IsNullOrWhiteSpace(vrchatDetail) && vrchatDetail != vrchatState) vrchatState += "\n" + vrchatDetail;
        var text = $"{ProductDisplayName} V{AppVersion}\nWindows build: {Environment.OSVersion.Version.Build}\n" +
            $"Face source: {_trackingSourceLive.Text}\n\n{_actionSeverity.Text}: {_actionTitle.Text}\n{_actionDetail.Text}\n{_actionNext.Text}\n\n" +
            _compatibilityDiagnostic + "\n\nTRACKING HEALTH\n" + _trackingHealth.DiagnosticText() +
            "\n\nVRCHAT OSC\nOutput: " + route + "\n" + vrchatState + "\nSelected face adjustments: " +
            (outputs.Length == 0 ? "none" : string.Join(", ", outputs)) +
            "\n\nSHARING\nCommon personal paths and connection identifiers are hidden. Review the log before posting.\n\nACTIVITY\n" + ActivityDiagnosticText();
        return HubDiagnosticPrivacy.Sanitize(text, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            GetConfiguredAdbTarget(), _environment.GetSavedWirelessTarget());
    }

    private Action<string> _writeDiagnosticClipboard = Clipboard.SetText;
    private Func<SaveFileDialog, IWin32Window, DialogResult> _chooseDiagnosticFile = static (dialog, owner) => dialog.ShowDialog(owner);

    private void CopyDiagnostics()
    {
        try
        {
            _writeDiagnosticClipboard(DiagnosticText());
            UpdateActivityDisplayTools("Diagnostics copied.");
        }
        catch (Exception error)
        {
            AppendLog("Could not copy diagnostics: " + error.Message);
            UpdateActivityDisplayTools("Could not copy diagnostics. Try Save log.", failed: true);
        }
    }

    private void SaveDiagnostics()
    {
        using var dialog = new SaveFileDialog { Title = "Save diagnostics", Filter = "Text log (*.txt)|*.txt", FileName = "Qpro-diagnostics.txt", OverwritePrompt = true, RestoreDirectory = true };
        try
        {
            if (_chooseDiagnosticFile(dialog, this) != DialogResult.OK) return;
            File.WriteAllText(dialog.FileName, DiagnosticText());
            UpdateActivityDisplayTools("Diagnostics saved.");
        }
        catch (Exception error)
        {
            AppendLog("Could not save diagnostics: " + error.Message);
            UpdateActivityDisplayTools("Could not save diagnostics. Try another file.", failed: true);
        }
    }

    private async Task CheckHeadsetCompatibilityAsync()
    {
        if (_previewOnly || _compatibilityChecking || UtilityActionIsBusy()) return;
        if (_starting || _stopping || LiveTrackingRunning)
        {
            SetActionFeedback("Compatibility check is waiting", "Stop Qpro live overrides before checking the headset.", "Press Stop tracking, then retry the compatibility check.");
            return;
        }
        _compatibilityChecking = _utilityActionRunning = true;
        _compatibilityDiagnostic = "Headset compatibility check is in progress; no current result is verified.";
        _checkCompatibility!.Enabled = false;
        UpdateControlState();
        SetActionFeedback("Checking headset compatibility", "Reading the model, firmware and eye-engine identity. No tracking changes are applied.", "Keep the headset connected and awake until the result appears.");
        try
        {
            if (!await HasQuestAsync()) throw new InvalidOperationException("No single authorized headset is connected. Connect by USB or use Connect to Quest, then allow USB debugging.");
            AppendLog("[Compatibility] Read-only headset and tracking-engine check started.");
            var start = PowerShellStart("prepare-eye-model.ps1", ["-Diagnose"], hidden: true);
            var result = await HubProcessResult.RunAsync(start, TimeSpan.FromSeconds(70));
            _compatibilityDiagnostic = result.Diagnostics;
            foreach (var line in result.Diagnostics.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                AppendLog("[Compatibility] " + line);
            if (result.TimedOut)
                throw new TimeoutException("The headset did not complete its read-only check within 70 seconds. Reconnect it and retry.");
            if (result.CleanupError is not null)
                throw new InvalidOperationException(result.CleanupError);
            if (result.ExitCode != 0)
                throw new InvalidOperationException($"The compatibility checker failed with code {result.ExitCode}. Check Activity for its complete output.");
            if (!HubCompatibilityReport.TryParse(result.Output, out var report) || report is null)
                throw new InvalidOperationException("The checker returned an incomplete compatibility report. Extract the complete ZIP and retry.");
            ApplyCompatibilityReport(report);
            AppendLog("[Compatibility] " + _compatibilityIdentity.Text);
            AppendLog("[Compatibility] " + _compatibilityGaze.Text);
        }
        catch (Exception error)
        {
            _compatibilityDiagnostic = "CURRENT CHECK FAILED: " + error.Message + "\n" + _compatibilityDiagnostic;
            _compatibilityIdentity.Text = "Headset verification did not complete.";
            _compatibilitySummary.Text = "Feature support remains unverified; check Activity for the missing prerequisite.";
            _compatibilitySummary.ForeColor = Warning;
            _compatibilityCameras.Text = "Camera tracking: not verified";
            _compatibilityGaze.Text = "Independent gaze: not verified";
            _compatibilityNext.Text = "Check the connection, root permission and PC runtime, then retry. No compatibility result is assumed.";
            AppendLog("[Compatibility] " + error.Message);
            SetActionFeedback("Headset check needs attention", error.Message, "Read the error above, fix the connection or setup issue it names, then press Check headset compatibility again.", true);
        }
        finally
        {
            _compatibilityChecking = _utilityActionRunning = false;
            if (!IsDisposed) { _checkCompatibility!.Enabled = true; UpdateControlState(); }
        }
    }

    private void ApplyCompatibilityReport(HubCompatibilityReport report)
    {
        _compatibilityIdentity.Text = $"{report.Model} · build {report.BuildIncremental}\n{report.BuildDisplayId} · ADB and root checked at {DateTime.Now:HH:mm}";
        _compatibilitySummary.Text = report.HasActiveMagiskGaze
            ? "Magisk gaze module detected. Hub gaze setup is optional and can be skipped."
            : !report.EngineSupported
            ? "Independent gaze: engine unsupported. Other features are checked separately."
            : !report.CanPrepareGaze ? "Independent gaze: headset setup needs attention."
            : report.EngineProfileValidation == "firmware-analysis" ? "Independent gaze: engine recognized from firmware files; live tracking still needs testing."
            : "Independent gaze: engine recognized; preparation and live input check still needed.";
        _compatibilitySummary.ForeColor = report.NeedsAttention ? Warning : Muted;
        _compatibilityCameras.Text = "Camera tracking: Quest Pro and root verified; camera frames and GPU are checked when tracking starts";
        _compatibilityGaze.Text = "Gaze detail: " + report.Summary;
        _compatibilityGaze.ForeColor = report.NeedsAttention ? Warning : Muted;
        _compatibilityNext.Text = report.NextStep;
        // A report is an observation, never permission to bypass the launcher's
        // exact engine, stock model and recovery checks on the next session.
        RememberGazeCompatibility(report);
        SetActionFeedback("Headset compatibility checked", report.Summary, report.NextStep,
            severity: report.NeedsAttention ? ActivitySeverity.Warning : ActivitySeverity.Normal);
    }
}
