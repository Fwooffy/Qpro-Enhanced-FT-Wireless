using System.Diagnostics;
using System.ComponentModel;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.IO.Compression;
using System.Media;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qpro.Shared;

namespace QproFaceTracking.Hub;

internal sealed partial class HubForm
{
    // Setup, capture, and training all use the same private Python runtime.
    // Keep their child processes mutually exclusive so setup cannot replace
    // a virtual environment while a trainer is using it.
    private bool _utilityActionRunning;
    private bool _gazeRecoveryRunning;
    private bool _trackingCleanupPending;
    private Task<bool>? _trackingStop;
    private bool LiveTrackingRunning => _directSession is not null || _backupFaceSession is not null || _trackingProcesses.Any(p => !p.HasExited);
    private bool WorkerTrackingSelected => _gaze.Checked || _tongue.Checked || _pupil.Checked || _hybridHands.Checked || _controllerTouchpad.Checked;

    private bool UtilityActionIsBusy(bool allowTrackingTransition = false)
    {
        if (_closingInProgress || _faceRouteChanging) return true;
        if (!allowTrackingTransition && (_starting || _stopping))
        {
            SetActionFeedback("Tracking is changing state", "Wait for tracking startup or cleanup to finish before starting another action.", "Press Stop tracking to cancel startup, then wait for cleanup.");
            return true;
        }
        if (_trackingCleanupPending)
        {
            MessageBox.Show(this, "Tracking cleanup has not finished. Press Stop tracking again and check Activity before starting another action or closing the Hub.",
                "Tracking cleanup is pending", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return true;
        }
        if (_gazeRecoveryRunning)
        {
            MessageBox.Show(this, "Wait for the stock eye-model recovery to finish.",
                "Qpro is restoring tracking", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return true;
        }
        if (!allowTrackingTransition && LiveTrackingRunning)
        {
            MessageBox.Show(this, "Stop Qpro tracking before starting setup, capture, or training.",
                "Stop tracking first", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return true;
        }
        if (!_utilityActionRunning && !_setupActionRunning && !_datasetOperationBusy)
            return false;
        MessageBox.Show(this, "Wait for the current setup, capture, or training action to finish.",
            "Qpro is busy", MessageBoxButtons.OK, MessageBoxIcon.Information);
        return true;
    }

    private void ReloadProfiles()
    {
        ImportAdjacentPersonalModels();
        var selectedEye = (_eyeProfiles.SelectedItem as FileChoice)?.Primary;
        var selectedTongue = (_tongueModels.SelectedItem as FileChoice)?.Primary;
        var selectedManaged = (_modelList.SelectedItem as FileChoice)?.Primary;
        _eyeProfiles.Items.Clear();
        var calibrationDir = Path.Combine(_root, "calibration");
        if (Directory.Exists(calibrationDir))
        {
            foreach (var path in Directory.GetFiles(calibrationDir, "qpro-independent-visual-axis-v*.json")
                         .OrderByDescending(VersionFromPath))
            {
                var version = VersionFromPath(path);
                _eyeProfiles.Items.Add(new FileChoice(version == 2 ? "Developer mapping v2 (current)" : $"Visual-axis mapping v{version}", path));
            }
        }
        SelectOrFirst(_eyeProfiles, selectedEye);

        _tongueModels.Items.Clear();
        _modelList.Items.Clear();
        var modelsDir = Path.Combine(_root, "models");
        if (Directory.Exists(modelsDir))
        {
            foreach (var gate in Directory.GetFiles(modelsDir, "qpro-stereo-tongue-v*-gate.pt")
                         .OrderBy(path => IsExperimentalTongueModel(VersionFromPath(path)))
                         .ThenByDescending(VersionFromPath))
            {
                var version = VersionFromPath(gate);
                var direction = Path.Combine(modelsDir, $"qpro-stereo-tongue-v{version}-direction.pt");
                if (File.Exists(direction))
                {
                    if (HubLegacyModelIdentity.IsObsoleteBundledModel(_root, gate, direction)) continue;
                    var metadata = ReadModelMetadata(version);
                    var choice = new FileChoice(ModelDisplayName(version), gate, direction,
                        IsExperimentalModelMetadata(metadata), HasMoustacheModelIcon(metadata));
                    _tongueModels.Items.Add(choice);
                    _modelList.Items.Add(choice);
                }
            }
        }
        var defaultTongue = HubModelSelection.ChooseGatePath(_tongueModels.Items.Cast<FileChoice>()
            .Select(choice => new HubModelOption(choice.Primary, VersionFromPath(choice.Primary),
                ReadModelMetadata(VersionFromPath(choice.Primary)))), selectedTongue);
        SelectOrFirst(_tongueModels, defaultTongue);
        SelectOrFirst(_modelList, selectedManaged);
        _modelEmpty.Visible = _modelList.Items.Count == 0;
        if (_modelEmpty.Visible) _modelEmpty.BringToFront();
        UpdateTongueModelNote();
        ReloadDatasetQueues();
        UpdateControlState();
    }

    private void ImportAdjacentPersonalModels()
    {
        if (_adjacentModelsImported) return;
        _adjacentModelsImported = true;

        var releaseParent = Directory.GetParent(_root);
        if (releaseParent is null || !releaseParent.Name.Equals("dist", StringComparison.OrdinalIgnoreCase)) return;

        var destination = Path.Combine(_root, "models");
        Directory.CreateDirectory(destination);
        var imported = new List<int>();
        foreach (var sibling in releaseParent.GetDirectories("QproFaceTracking-*").OrderByDescending(directory => directory.LastWriteTimeUtc))
        {
            if (string.Equals(sibling.FullName.TrimEnd(Path.DirectorySeparatorChar), _root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) continue;
            var source = Path.Combine(sibling.FullName, "models");
            if (!Directory.Exists(source)) continue;
            foreach (var gate in Directory.GetFiles(source, "qpro-stereo-tongue-v*-gate.pt").OrderByDescending(VersionFromPath))
            {
                var version = VersionFromPath(gate);
                if (version <= 0) continue;
                var sourceDirection = Path.Combine(source, $"qpro-stereo-tongue-v{version}-direction.pt");
                if (HubLegacyModelIdentity.IsObsoleteBundledModel(sibling.FullName, gate, sourceDirection)) continue;
                try
                {
                    var sourceMetadata = Path.Combine(source, $"qpro-stereo-tongue-v{version}.metadata.json");
                    if (File.Exists(sourceMetadata))
                    {
                        var metadata = JsonNode.Parse(File.ReadAllText(sourceMetadata))?.AsObject();
                        // Obsolete combined bundles require the exact identity above.
                        // A modified legacy copy remains eligible for carry-forward.
                        if (metadata?["modelKind"]?.GetValue<string>() != "developer-lower-face" &&
                            HubModelMetadata.IsBundledDeveloper(version, metadata)) continue;
                    }
                }
                catch (Exception error) when (error is IOException or JsonException or InvalidOperationException) { }
                var destinationGate = Path.Combine(destination, Path.GetFileName(gate));
                var destinationDirection = Path.Combine(destination, Path.GetFileName(sourceDirection));
                if (!File.Exists(sourceDirection) || File.Exists(destinationGate) || File.Exists(destinationDirection)) continue;

                File.Copy(gate, destinationGate, false);
                File.Copy(sourceDirection, destinationDirection, false);
                foreach (var companion in Directory.GetFiles(source, $"qpro-stereo-tongue-v{version}.*")
                             .Concat(Directory.GetFiles(source, $"qpro-stereo-tongue-v{version}-*.torchscript.pt")))
                {
                    var target = Path.Combine(destination, Path.GetFileName(companion));
                    if (!File.Exists(target)) File.Copy(companion, target, false);
                }
                imported.Add(version);
            }
        }
        if (imported.Count > 0)
            AppendLog($"Carried personal tongue model{(imported.Count == 1 ? string.Empty : "s")} v{string.Join(", v", imported.Distinct().Order())} forward from the previous release.");
    }

    private const string DeveloperModelGuidance = "Developer tongue model: tongue visibility improved in a fresh capture from one clean-shaven developer. Some pose and direction checks remain below the release criteria; independent wearer validation is pending. Quick refinement can adapt a copy to your face.";

    private void UpdateTongueModelNote()
    {
        var model = _tongueModels.SelectedItem as FileChoice;
        var version = model is null ? 0 : VersionFromPath(model.Primary);
        var metadata = model is null ? null : ReadModelMetadata(version);
        _tongueModelNote.Text = HubModelMetadata.IsDeveloper(metadata)
            ? DeveloperModelGuidance
            : model?.HasMoustacheIcon == true
            ? "Highly experimental: includes the Mustachio beard/moustache training branch. Independent clean-shaven validation is pending. The Developer tongue model remains available."
            : model?.IsExperimental == true
                ? "Highly experimental tongue model. Independent wearer validation is pending. The Developer tongue model remains available."
                : version == 8
            ? "Trained only on the developer. It is suitable for a first demo; quick refinement is recommended for another wearer."
            : model is null
                ? "No complete gate/direction model pair was found."
                : "Personal tongue model discovered in this release folder. Your other models stay available.";
        _tongueModelNote.Text += " Stop tracking before changing models, then press Start tracking to load the selection.";
    }

    private async Task<IReadOnlyList<string>> CapturePrerequisitesAsync()
    {
        if (_previewDataInteraction is { } interaction) return await interaction.CapturePrerequisites();
        var missing = new List<string>();
        if (FindAdb() is null) missing.Add("re-extract the release to restore the bundled Android tools");
        else if (!await HasQuestAsync()) missing.Add("connect and authorize the rooted Quest Pro over USB or wireless ADB");
        else if (await QuestIdentityProblemAsync() is { } identityProblem) missing.Add(identityProblem);
        if (!HubProcessProbe.AnyRunning("vrserver")) missing.Add("start SteamVR");
        if (!DataRuntimeReady()) missing.Add("open First-time setup and set up the PC runtime");
        return missing;
    }

    private async Task ConfirmCaptureAsync(TongueDatasetKind kind)
    {
        if (!DataActionsAvailable || UtilityActionIsBusy()) return;
        bool captureAttempted = false;
        _datasetOperationBusy = true;
        UpdateControlState();
        try
        {
            var missing = await CapturePrerequisitesAsync();
            if (_closingInProgress || IsDisposed || Disposing) return;
            if (missing.Count > 0)
            {
                DataMessage("Before recording\n\n• " + string.Join("\n• ", missing) +
                    "\n\nLeave face sharing enabled so the trainer receives the streaming app's native TongueOut reference.",
                    "Capture is not ready");
                return;
            }
            var title = kind switch
            {
                TongueDatasetKind.Quick => "Start quick tongue refinement?",
                TongueDatasetKind.Focused => "Start focused tongue capture?",
                _ => "Start full tongue capture?",
            };
            var estimate = kind == TongueDatasetKind.Full ? "about 60–120 minutes" : "about 15–30 minutes";
            var purpose = kind switch
            {
                TongueDatasetKind.Quick => "Record tongue poses to refine the selected model for your face.",
                TongueDatasetKind.Focused => "Record diagonal tongue poses and matching hidden and visible poses with facial hair. Keep your tongue visible in both camera views on each visible card.",
                _ => "Record a broad set of tongue poses to train a new model independently of the current one.",
            };
            if (DataMessage($"Estimated capture time is {estimate}.\n\n{purpose}\n\nA guided camera window will open. Press Q to stop safely.",
                title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            var recordPath = Path.GetFullPath(Path.Combine(_root, "captures",
                $"questpro-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.qpcap"));
            bool steamLabels = _environment.SteamLinkSelected && DirectSelected;
            bool succeeded;
            try
            {
                if (!AcquireFaceExtras())
                    throw new InvalidOperationException("Another Companion window is using face tracking, or the selected output changed. Stop its tracking before recording.");
                if (BackupSelected && await BackupModuleProblemAsync(captureLabels: true) is { } backupProblem)
                    throw new InvalidOperationException(backupProblem);
                if (_closingInProgress || IsDisposed || Disposing) return;
                if (!SelectedRouteStillCurrent) throw new InvalidOperationException("Face output changed in another Companion window. Check the selected route before recording.");
                if (!BackupSelected && !EnsureDirectOwnership())
                    throw new InvalidOperationException("Check the selected face output in First-time setup before recording.");
                if (steamLabels) await SetNativeCaptureLabelsAsync(true);
                captureAttempted = true;
                succeeded = await RunDatasetWorkflowAsync(
                    kind switch
                    {
                        TongueDatasetKind.Quick => "Quick refinement capture",
                        TongueDatasetKind.Focused => "Focused tongue capture",
                        _ => "Full tongue capture",
                    },
                    "build-and-run.ps1",
                    [.. (DirectSelected ? new[] { "-DirectVrchat" } : Array.Empty<string>()), "-TrackingSource", _environment.TrackingSourceArgument, "-RecordPath", recordPath,
                    kind switch
                    {
                        TongueDatasetKind.Quick => "-TongueRefinementCalibration",
                        TongueDatasetKind.Focused => "-TongueArcCalibration",
                        _ => "-TongueStillCalibration",
                    }]);
            }
            finally
            {
                try { if (steamLabels) await SetNativeCaptureLabelsAsync(false); }
                finally { ReleaseFaceExtras(); }
            }
            var dataset = ReadDataset(Path.ChangeExtension(recordPath, ".qpsession.json"), kind)?.Dataset;
            if (dataset is null)
            {
                AppendLog("Recording needs attention. The recording or its session details are missing or unreadable. Check the captures folder before retrying.");
                return;
            }
            if (!dataset.Completed || !succeeded)
                AppendLog($"Recording interrupted. {dataset.CaptureSummary}. This recording needs attention. Review it in Saved recordings.");
            if (dataset.SampleCount == 0)
            {
                AppendLog("Recording needs attention. No usable stills remain. Record again and press Space to keep each pose.");
                return;
            }
            if (!succeeded) return;
            if (dataset.MissingRequiredPoses > 0)
            {
                var poses = dataset.MissingRequiredPoses == 1 ? "1 required pose is" : $"{dataset.MissingRequiredPoses} required poses are";
                AppendLog($"Recording needs attention. {poses} incomplete. Repeat the focused recording and meet the minimum on each required pose before training.");
            }
            else if (dataset.LabelsMissing)
                AppendLog("Recording needs attention. Native reference labels are missing. Restore the matching labels file or enable face sharing and record again.");
            if (_closingInProgress || IsDisposed || Disposing) return;
            var proposed = dataset.DisplayName.StartsWith("Dataset ", StringComparison.Ordinal)
                ? kind switch
                {
                    TongueDatasetKind.Quick => "My tongue refinement",
                    TongueDatasetKind.Focused => "My diagonal and facial hair refinement",
                    _ => "My full tongue dataset",
                }
                : dataset.DisplayName;
            var name = PromptForText(
                "Name this dataset",
                dataset.CaptureSummary + Environment.NewLine + (dataset.ReadyToTrain
                    ? "Choose a name for this recording and its trained model."
                    : $"Saved for review · {dataset.Status}. Check Activity for details."),
                proposed);
            if (name is not null)
            {
                SetDatasetDisplayName(dataset.SessionPath, name);
                AppendLog($"Dataset saved as “{name}”.");
            }
        }
        catch (Exception error) { ShowWorkflowFailure("Capture result", error); }
        finally
        {
            _datasetOperationBusy = false;
            if (!IsDisposed && !Disposing)
            {
                if (captureAttempted) ReloadDatasetQueues();
                UpdateControlState();
                RequestNativeIdleRefresh();
            }
        }
    }

    private Task<bool> RunSetupStepAsync(string label, string script, string completed, string next, params string[] args) =>
        RunSetupStepCoreAsync(label, script, completed, next, true, args);

    private async Task<bool> RunSetupStepCoreAsync(string label, string script, string completed, string next, bool showCompletion, params string[] args)
    {
        if (!SetupCommandsAvailable || !TryBeginSetupProgress(label)) return false;
        var succeeded = false;
        var cancelled = false;
        try { succeeded = await RunSetupCommandAsync(label, script, args); }
        catch (OperationCanceledException)
        {
            cancelled = true;
            AppendLog(label + " cancelled. No following setup step will run.");
        }
        catch (Exception error) { ShowWorkflowFailure(label, error); }
        finally
        {
            if (script.Equals("Install-QproRocm.ps1", StringComparison.OrdinalIgnoreCase)) _rocmInstallRunning = false;
            FinishSetupProgress(succeeded, label);
        }
        if (cancelled && !IsDisposed && !Disposing)
        {
            _setupProgressStatus.Text = label + " cancelled. You can retry when ready.";
            _setupProgressStatus.ForeColor = Muted;
        }
        if (!succeeded || _previewOnly) return succeeded;
        UpdateSetupStepStyles();
        if (showCompletion)
        {
            PlaySfx("succeed.wav");
            MessageBox.Show(this, completed + "\n\n" + next, "Setup step complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        return true;
    }

    private async Task PrepareGazeAsync()
    {
        if (_previewOnly || UtilityActionIsBusy()) return;
        if (HasActiveMagiskGaze)
        {
            UpdateGazeSetupStatus();
            SetActionFeedback("Independent gaze is provided by Magisk",
                "The detected Magisk gaze module already supplies this feature. Hub gaze preparation is disabled.",
                "Skip Check gaze setup and Prepare gaze. You can still use pupil, eyebrow and tongue features.");
            return;
        }
        var adb = FindAdb();
        if (adb is null)
        {
            PlaySfx("warning.wav");
            MessageBox.Show(
                this,
                "The bundled Android tools could not be found.\n\nRe-extract the complete Qpro Companion release and confirm that platform-tools\\adb.exe is present, then try Prepare gaze again.",
                "Android tools are missing",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        var connection = await RunAdbProbeAsync(adb, ["devices"]);
        var deviceLines = connection.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Skip(1)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();
        var connected = await HasQuestAsync();
        if (_closingInProgress) return;
        if (!connection.Completed || !connected)
        {
            var stateHint = deviceLines.Any(line => line.Contains("\tunauthorized", StringComparison.OrdinalIgnoreCase))
                ? "The headset is listed as unauthorized. Put it on and accept the debugging authorization prompt."
                : deviceLines.Any(line => line.Contains("\toffline", StringComparison.OrdinalIgnoreCase))
                    ? "The headset is listed as offline. Reconnect wireless ADB or the USB cable and try again."
                    : "No authorized headset was found over ADB.";
            PlaySfx("warning.wav");
            MessageBox.Show(
                this,
                stateHint + "\n\nFor wireless use, run Connect-QproWireless.cmd and then Launch-QproWireless.cmd. Confirm the headset is awake and Magisk Shell access is granted. USB is also supported. Then press Prepare gaze again.",
                "Quest Pro not found over ADB",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        var target = GetConfiguredAdbTarget();
        var rootArguments = string.IsNullOrWhiteSpace(target)
            ? new[] { "shell", "su", "-c", "id" }
            : new[] { "-s", target, "shell", "su", "-c", "id" };
        var root = await RunAdbProbeAsync(adb, rootArguments, 8);
        if (_closingInProgress) return;
        if (!root.Completed || root.ExitCode != 0 || !root.Output.Contains("uid=0", StringComparison.OrdinalIgnoreCase))
        {
            PlaySfx("warning.wav");
            MessageBox.Show(
                this,
                "ADB can see your Quest Pro, but root access was not granted.\n\nIndependent gaze requires a rooted headset. Confirm that the headset is rooted, then open Magisk and grant Superuser access to Shell / ADB Shell (com.android.shell). Keep the headset awake and try Prepare gaze again.",
                "Quest Pro root access is unavailable",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }

        await RunSetupStepAsync(
            "Local gaze preparation",
            "prepare-eye-model.ps1",
            "Independent-gaze support is prepared.",
            $"Start {(_environment.SteamLinkSelected ? "Steam Link" : "Virtual Desktop")}, SteamVR, and VRChat with OSC enabled. Enable Independent Eye Gaze only if you want the Hub method; Start tracking checks the prepared patch again.");
    }

    private bool TryBeginSetupProgress(string label)
    {
        if (UtilityActionIsBusy()) return false;
        // The clicked setup button is about to be disabled. Leave keyboard focus
        // on the form so WinForms does not focus a later control and scroll there.
        ActiveControl = null;
        _setupActionRunning = true;
        _setupProgressContainer.Visible = true;
        _setupProgress.IsIndeterminate = true;
        UpdateSetupProgressAnimation();
        _setupProgress.Value = 0;
        _setupProgressStatus.Text = label.Equals("PC runtime setup", StringComparison.OrdinalIgnoreCase)
            ? "Installing and verifying the private PC runtime… This can take several minutes."
            : label + " is running… Please keep this window open.";
        _setupProgressStatus.ForeColor = Warning;
        UpdateControlState();
        return true;
    }

    private void FinishSetupProgress(bool succeeded, string label)
    {
        _setupActionRunning = false;
        _setupProgressTimer.Stop();
        _setupProgress.IsIndeterminate = false;
        _setupProgress.Value = succeeded ? 100 : 0;
        _setupProgressStatus.Text = succeeded ? label + " completed successfully." : _actionTitle.Text + ". " + _actionNext.Text;
        _setupProgressStatus.ForeColor = succeeded ? Good : Bad;
        UpdateControlState();
    }

    private void SetSetupButtonsEnabled(bool enabled, bool? runtimeReady = null)
    {
        enabled &= !_closingInProgress && !_starting && !_stopping && !_trackingCleanupPending && !_gazeRecoveryRunning &&
            !_setupActionRunning && !_utilityActionRunning && !_datasetOperationBusy && !LiveTrackingRunning;
        _setupRuntimeButton.Enabled = enabled;
        _setupGpuType.Enabled = enabled;
        UpdateRuntimeRecoveryButtons(enabled);
        _setupGazeButton.Enabled = enabled && !HasActiveMagiskGaze;
        _recoverGazeButton.Enabled = enabled && !_gazeRecoveryRunning;
        _inspectGazeButton.Enabled = _recoverGazeButton.Enabled && !HasActiveMagiskGaze;
        _resetLegacyGazeButton.Enabled = _recoverGazeButton.Enabled;
        _enableWirelessButton.Enabled = enabled;
        _connectWirelessButton.Enabled = enabled;
        _pairWirelessButton.Enabled = enabled;
        _disableWirelessButton.Enabled = enabled;
        _reconnectUsbButton.Enabled = enabled && !_compatibilityChecking;
        _forgetUsbButton.Enabled = _reconnectUsbButton.Enabled && _environment.UsbHeadsetRemembered;
        _setupAmdButton.Enabled = enabled && AmdInstallEligible && (runtimeReady ?? BackendReady());
    }

    private async Task TrainTongueAsync(TongueDatasetKind kind)
    {
        if (!DataActionsAvailable || UtilityActionIsBusy()) return;
        var queue = kind switch
        {
            TongueDatasetKind.Quick => _quickDatasets,
            TongueDatasetKind.Focused => _focusedDatasets,
            _ => _fullDatasets,
        };
        if (queue.SelectedItem is not DatasetChoice selected)
        {
            DataMessage("Record a completed dataset with native TongueOut labels before training.", "No training data");
            return;
        }
        // A selected recording can change between the queue scan and Train.
        var dataset = ReadDataset(selected.Dataset.SessionPath, kind)?.Dataset;
        if (dataset is null || !dataset.ReadyToTrain)
        {
            if (dataset is null || dataset.LabelsMissing)
                DataMessage("The selected session, recording, or native reference labels are missing. Restore its files or record another dataset.",
                    "Dataset files are missing");
            else
                DataMessage($"The selected recording is unavailable for training · {dataset.Status}. Review saved recordings or record another dataset.",
                    "No training data");
            ReloadDatasetQueues();
            return;
        }
        var refinementParent = kind == TongueDatasetKind.Full ? null : _tongueModels.SelectedItem as FileChoice;
        var parentVersion = refinementParent is null ? 0 : VersionFromPath(refinementParent.Primary);
        if (kind != TongueDatasetKind.Full && (parentVersion <= 0 || !File.Exists(refinementParent!.Primary) ||
            !File.Exists(refinementParent.Secondary)))
        {
            DataMessage("Select a paired tongue model on Facial tracking before training a refinement.", "Select a base model");
            return;
        }
        if (!DataRuntimeReady())
        {
            DataMessage("Open First-time setup and set up the PC runtime, then retry training.", "Training runtime is missing");
            return;
        }
        var trainingArguments = new List<string> { "-SessionPath", dataset.SessionPath };
        if (parentVersion > 0)
        {
            trainingArguments.AddRange(["-BaseVersion", parentVersion.ToString()]);
            AppendLog($"Refinement will extend the selected tongue model: {refinementParent!.Label}.");
        }
        _datasetOperationBusy = true;
        UpdateControlState();
        try
        {
            BeginTrainingProgress(kind);
            var versionsBefore = TongueModelVersions().ToHashSet();
            var succeeded = await RunDatasetWorkflowAsync(
                kind switch
                {
                    TongueDatasetKind.Quick => "Personal refinement training",
                    TongueDatasetKind.Focused => "Focused refinement training",
                    _ => "Full tongue training",
                },
                kind == TongueDatasetKind.Full ? "train-latest-tongue-stills.ps1" : "train-latest-tongue-refinement.ps1",
                trainingArguments.ToArray());
            if (!succeeded) { FinishTrainingProgress(false); return; }
            var created = TongueModelVersions().Where(version => !versionsBefore.Contains(version)).OrderDescending().FirstOrDefault();
            if (created <= 0)
                throw new InvalidOperationException("The training helper exited successfully, but no complete new model pair was found. Check Activity and the selected dataset before retrying.");
            if (created > 0)
            {
                JsonObject? resultMetadata = ReadModelMetadata(created);
                JsonObject? classification = HubModelMetadata.CreateRefinementClassification(resultMetadata,
                    parentVersion > 0 ? ReadModelMetadata(parentVersion) : null);
                if (parentVersion > 0)
                {
                    classification ??= new JsonObject();
                    JsonObject? parentMetadata = ReadModelMetadata(parentVersion);
                    classification["parentVersion"] = parentVersion;
                    classification["parentDisplayName"] = ModelFriendlyName(parentVersion, parentMetadata);
                    classification["parentModelKind"] = HasMoustacheModelIcon(parentMetadata)
                        ? "mustachio-experimental" : parentMetadata?["modelKind"]?.DeepClone();
                    HubModelMetadata.CopyDeveloperParentDetails(parentMetadata, classification);
                    if (IsExperimentalModelMetadata(parentMetadata)) classification["isExperimental"] = true;
                }
                WriteModelMetadata(created, dataset.DisplayName, dataset.SessionPath, kind switch
                {
                    TongueDatasetKind.Quick => "quick refinement",
                    TongueDatasetKind.Focused when dataset.LegacyDiagonalOnly => "legacy diagonal-only refinement",
                    TongueDatasetKind.Focused => "focused diagonal and facial hair refinement",
                    _ => "full personal dataset",
                }, classification);
                AppendLog($"Model v{created} named “{dataset.DisplayName}”.");
            }
            ReloadProfiles();
            if (created > 0)
            {
                var trainedGate = Path.Combine(_root, "models", $"qpro-stereo-tongue-v{created}-gate.pt");
                for (var index = 0; index < _tongueModels.Items.Count; index++)
                {
                    if (_tongueModels.Items[index] is FileChoice choice &&
                        string.Equals(choice.Primary, trainedGate, StringComparison.OrdinalIgnoreCase))
                    {
                        _tongueModels.SelectedIndex = index;
                        AppendLog($"Selected new tongue model v{created} for the next tracking session.");
                        break;
                    }
                }
            }
            FinishTrainingProgress(created > 0);
            if (created > 0)
            {
                PlaySfx("trainingComplete.wav");
                DataMessage($"“{dataset.DisplayName}” is available as tongue model v{created}.", "Tongue model ready");
            }
        }
        catch (Exception error)
        {
            FinishTrainingProgress(false);
            ShowWorkflowFailure("Training result", error);
        }
        finally { _datasetOperationBusy = false; UpdateControlState(); }
    }

    private void ShowWorkflowFailure(string label, Exception error)
    {
        AppendLog($"{label} failed: {error}");
        var failure = HubActionFailure.Explain(label, error.Message, string.Empty);
        SetActionFeedback(failure.Title, failure.Detail, failure.NextStep, true);
        MessageBox.Show(this, failure.Detail + "\n\nNext: " + failure.NextStep,
            failure.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private async Task<List<string>> TrackingPrerequisitesAsync()
    {
        var missing = new List<string>();
        if (FaceAdjustmentsSelected && BackupSelected && await BackupModuleProblemAsync(checkSelectedFeatures: true) is { } backupProblem) missing.Add(backupProblem);
        if (FaceAdjustmentsSelected && !BackupSelected && !EnsureDirectOwnership())
            missing.Add("an available direct face output — check First-time setup");
        bool needsHeadsetRuntime = WorkerTrackingSelected;
        if (needsHeadsetRuntime && FindAdb() is null) missing.Add("the bundled Android tools — re-extract the complete release");
        else if (needsHeadsetRuntime && !await HasQuestAsync()) missing.Add(_environment.WirelessSelected
            ? "an authorized wireless Quest — use First-time setup to connect or pair it"
            : "an authorized Quest over USB — connect the cable and approve debugging");
        else if (needsHeadsetRuntime && await QuestIdentityProblemAsync() is { } identityProblem) missing.Add(identityProblem);
        if ((_environment.SteamLinkSelected || _hybridHands.Checked || _controllerTouchpad.Checked) && !HubProcessProbe.AnyRunning("vrserver")) missing.Add("SteamVR");
        if (needsHeadsetRuntime && !BackendReady()) missing.Add("the PC runtime — choose Native + extra tracking in First-time setup and install the PC runtime");
        if (_gaze.Checked && !EyeModelReady()) missing.Add("the locally prepared gaze patch — open Settings > Optional features > Gaze setup, then choose Prepare gaze");
        if (_gaze.Checked && _eyeProfiles.SelectedItem is null) missing.Add("an eye profile");
        if (_tongue.Checked && _tongueModels.SelectedItem is null) missing.Add("a paired tongue model");
        if (_pupil.Checked && !File.Exists(Path.Combine(_root, "pupil_dilation.py"))) missing.Add("the pupil estimation script — re-extract the complete release");
        AddControllerPrerequisites(missing);
        return missing;
    }

    private async Task StartTrackingAsync()
    {
        if (_starting || _stopping || _faceRouteChanging) return;
        if (UtilityActionIsBusy()) return;
        ApplyMagiskGazeControlGate(sessionEditable: !LiveTrackingRunning && !_trackingCleanupPending);
        _trackingProcesses.RemoveAll(p => p.HasExited);
        if (LiveTrackingRunning) { MessageBox.Show(this, "Tracking is already running."); return; }
        if (!FaceAdjustmentsSelected && !_hybridHands.Checked && !_controllerTouchpad.Checked)
        {
            MessageBox.Show(this, "Select a tracking feature to start. Native face tracking runs while Companion is open.");
            return;
        }
        bool workerTrackingRequested = WorkerTrackingSelected;
        _trackingStopAlert.BeginSession();
        _starting = true;
        StopTrackingHealth();
        var startCancellation = new CancellationTokenSource();
        _startCancellation = startCancellation;
        UpdateControlState();
        try
        {
            var missing = await TrackingPrerequisitesAsync();
            startCancellation.Token.ThrowIfCancellationRequested();
            if (IsDisposed || Disposing) return;
            if (missing.Count == 0 && FaceAdjustmentsSelected && !AcquireFaceExtras())
                missing.Add("exclusive access to the selected face output — stop face adjustments in other Companion windows and check the output route");
            if (missing.Count > 0)
            {
                SetActionFeedback("Tracking needs a few prerequisites", string.Join("; ", missing), "Complete the listed requirements, then retry Start tracking.", true);
                MessageBox.Show(this, "Before starting tracking, start or provide:\n\n• " +
                    string.Join("\n• ", missing), "Not ready");
                return;
            }

            AppendLog($"Face-tracking source for this session: {(_environment.SteamLinkSelected ? "Steam Link OSC (port 9015)" : "Virtual Desktop")}.");
            // Old calibration profiles remain on disk, but this UI's enabled
            // cheek toggles always select the native individual 1/0 mode.
            if (!_previewOnly)
            {
                HubCheekPuffPreference.Save(_individualCheekPuff.Checked, HubCheekPuffMode.Strong);
                HubCheekSuckPreference.Save(_individualCheekSuck.Checked, true);
            }
            _gazeFailureHandled = false;
            _gazeRecoveryConfirmed = false;
            File.Delete(_stopFile);
            _start.Enabled = false; _stop.Enabled = true;
            _runStatus.Text = "● Starting…"; _runStatus.ForeColor = Warning;
            BeginTrackingHealth();
            var selectedFace = FaceSelection();
            if (selectedFace.HasAdjustments && BackupSelected)
            {
                _cameraFaceWorkerExited = false;
                _backupFaceSession = new BackupFaceAdjustments(_previewOnly ? @"Local\QproPreview." + Guid.NewGuid().ToString("N") : null);
                UpdateDirectFaceAdjustments();
                if (!WorkerTrackingSelected) SetStatus(_runStatus, StatusKind.Neutral, "Face adjustments enabled for VRCFaceTracking");
            }
            else if (selectedFace.HasAdjustments)
            {
                await SuspendNativeIdleAsync();
                startCancellation.Token.ThrowIfCancellationRequested();
                CancelVrchatCheck();
                StartDirectTracking(selectedFace);
            }
            SetStatus(_inferenceStatus, StatusKind.Warning, _tongue.Checked ? "Detecting…" : "Idle");
            SetStatus(_pupilStatus, StatusKind.Warning, _pupil.Checked ? "Starting…" : "Idle");
            if (_gaze.Checked)
            {
                _gazeStartupInProgress = true;
                Process? gazeProcess = null;
                var gazeReadySignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _gazeStartupSignal = gazeReadySignal;
                try
                {
                    var eye = (FileChoice)_eyeProfiles.SelectedItem!;
                    _runStatus.Text = "● Checking independent gaze compatibility…";
                    AppendLog("Checking the prepared eye model against this headset before changing tracking. If compatible, Meta trackingservice restarts briefly during apply and restore.");
                    var gazeArguments = new List<string> { "-RuntimePreview", BackupSelected ? "-VrcftOutput" : "-DirectVrchat", "-CalibrationOutput", eye.Primary, "-StopFile", _stopFile };
                    if (!_cameraPreview.Checked) gazeArguments.Add("-NoWindow");
                    AppendLog(_cameraPreview.Checked ? "Independent gaze preview enabled; its display is limited to 20 FPS."
                        : "Independent gaze preview off; live gaze output continues without rendering a window.");
                    gazeProcess = StartManaged("Independent gaze", "native-eye-local-branch-test.ps1", gazeArguments.ToArray());
                    AppendLog("Waiting for a valid paired-eye gaze sample before starting cameras…");
                    bool gazeReady = await gazeReadySignal.Task.WaitAsync(TimeSpan.FromSeconds(90), startCancellation.Token);
                    if (!gazeReady || gazeProcess.HasExited)
                        throw new InvalidOperationException("Independent gaze stopped before a valid paired-eye sample arrived. See Activity for the exact error.");
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    if (gazeProcess is { HasExited: false })
                    {
                        AppendLog("Independent gaze did not become ready. Requesting its stock-model cleanup before starting other cameras…");
                        File.WriteAllText(_stopFile, DateTimeOffset.Now.ToString("O"));
                        using var cleanupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                        try { await gazeProcess.WaitForExitAsync(cleanupTimeout.Token); }
                        catch (OperationCanceledException)
                        {
                            throw new InvalidOperationException("Independent gaze cleanup is still running. Other cameras were not started; press Stop tracking and check Activity.", error);
                        }
                        if (!startCancellation.IsCancellationRequested && !_stopping) File.Delete(_stopFile);
                    }
                    await DisableFailedGazeAsync(error.Message);
                }
                finally
                {
                    if (ReferenceEquals(_gazeStartupSignal, gazeReadySignal)) _gazeStartupSignal = null;
                    _gazeStartupInProgress = false;
                }
                if (!_gazeFailureHandled && gazeProcess?.HasExited == true && !startCancellation.IsCancellationRequested)
                    await DisableFailedGazeAsync("The independent-gaze process exited during startup. See Activity.");
            }
            startCancellation.Token.ThrowIfCancellationRequested();
            FileChoice? lowerFaceModel = _tongueModels.SelectedItem as FileChoice;
            var cameraPlan = HubCameraTrackingLaunch.Create(new(
                _environment.TrackingSourceArgument, _tongue.Checked, lowerFaceModel?.Primary, lowerFaceModel?.Secondary,
                _fps.SelectedItem?.ToString() ?? "24", _smoothing.Value, VisibilityModeValue(),
                _pupil.Checked, PupilSensitivityValue(), _cameraPreview.Checked, _stopFile, ProcessingProfileValue(), DirectSelected));
            Task<HubTrackingExitFeedback?>? cameraExitResult = null;
            if (cameraPlan.Required)
            {
                if (_tongue.Checked && lowerFaceModel is not null)
                    AppendLog($"Tongue model selected for this session: v{VersionFromPath(lowerFaceModel.Primary)} (gate: {Path.GetFileName(lowerFaceModel.Primary)}; direction: {Path.GetFileName(lowerFaceModel.Secondary)}).");
                AppendLog("Camera outputs for this session: " + cameraPlan.OutputDescription);
                var supervisedArguments = cameraPlan.Arguments.Concat(new[]
                {
                    "-CompanionPid", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "-CompanionStartFileTime", Process.GetCurrentProcess().StartTime.ToUniversalTime().ToFileTimeUtc()
                        .ToString(System.Globalization.CultureInfo.InvariantCulture)
                }).ToArray();
                StartManaged(_tongue.Checked ? "Camera tracking" : "Pupil tracking",
                    "build-and-run.ps1", out cameraExitResult, supervisedArguments);
            }
            StartControllerInput();
            startCancellation.Token.ThrowIfCancellationRequested();
            bool workersRunning = _trackingProcesses.Any(p => !p.HasExited);
            if (!workersRunning && workerTrackingRequested)
            {
                // A short-lived worker can exit before its final stderr callback.
                // Keep this startup's result until it is read, before automatic
                // Stop removes the process and suppresses delayed UI feedback.
                if (cameraExitResult is not null)
                {
                    var feedback = await HubTrackingExitFeedback.WaitForStartupAsync(cameraExitResult, startCancellation.Token);
                    startCancellation.Token.ThrowIfCancellationRequested();
                    if (feedback is not null) throw new HubTrackingStartupException(feedback);
                }
                throw new InvalidOperationException("The selected tracking processes did not remain running. Check Activity before retrying.");
            }
            if (!_gazeFailureHandled && workerTrackingRequested)
            {
                _runStatus.Text = (_hybridHands.Checked || _controllerTouchpad.Checked)
                    ? "● Waiting for valid controller input…" : cameraPlan.Required ? "● Waiting for camera output…" : "● Independent gaze source ready";
                _runStatus.ForeColor = (_hybridHands.Checked || _controllerTouchpad.Checked || cameraPlan.Required) ? Warning : Good;
            }
            UpdateControlState();
        }
        catch (OperationCanceledException) when (startCancellation.IsCancellationRequested)
        {
            AppendLog("Tracking startup cancelled by Stop tracking.");
        }
        catch (Exception error)
        {
            var startupFeedback = (error as HubTrackingStartupException)?.Feedback;
            AppendLog((startupFeedback is { IsError: false } ? "WARNING: Tracking startup stopped: " : "START FAILED: ") + error.Message);
            var failure = HubActionFailure.Explain("Tracking", error.Message, error.Message);
            SetActionFeedback(startupFeedback?.Title ?? failure.Title, startupFeedback?.Detail ?? error.Message,
                startupFeedback?.NextStep ?? failure.NextStep, startupFeedback?.IsError ?? true,
                startupFeedback is { IsError: false } ? ActivitySeverity.Warning : ActivitySeverity.Error);
            await StopTrackingAsync();
            MessageBox.Show(this, startupFeedback is null ? error.Message : startupFeedback.Detail + "\n\nNext: " + startupFeedback.NextStep,
                "Tracking did not start");
        }
        finally
        {
            _starting = false;
            if (!LiveTrackingRunning)
            {
                StopTrackingHealth();
                if (!_trackingCleanupPending) ReleaseFaceExtras();
            }
            if (ReferenceEquals(_startCancellation, startCancellation)) _startCancellation = null;
            startCancellation.Dispose();
            UpdateControlState();
            RequestNativeIdleRefresh();
        }
    }

    private async Task StopTrackingAsync()
    {
        await TryStopTrackingAsync();
    }

    private Task<bool> TryStopTrackingAsync()
    {
        if (_trackingStop is { IsCompleted: false }) return _trackingStop;
        return _trackingStop = StopTrackingCoreAsync();
    }

    private async Task<bool> StopTrackingCoreAsync()
    {
        if (_stopping) return false;
        _stopping = true;
        StopTrackingHealth();
        bool gazeRestoreFailed = false;
        bool stopRequestFailed = false;
        _startCancellation?.Cancel();
        _runStatus.Text = "● Stopping cleanly…"; _runStatus.ForeColor = Warning;
        UpdateControlState();
        try
        {
            _backupFaceSession?.Dispose();
            _backupFaceSession = null;
            await StopDirectTrackingAsync();
            RequestNativeIdleRefresh();
            RequestTrackingStop();
            var deadline = DateTime.UtcNow.AddSeconds(18);
            while (_trackingProcesses.Any(p => !p.HasExited) && DateTime.UtcNow < deadline)
                await Task.Delay(250);
            if (_trackingProcesses.Any(p => !p.HasExited))
            {
                _trackingCleanupPending = true;
                AppendLog("Tracking cleanup is still running. The stop request remains active; press Stop tracking again if needed, or Q if the preview is still open.");
            }
            else
            {
                // Drain final stdout before inspecting the recovery marker. An
                // exit code alone cannot prove that the headset was restored.
                var drained = await Task.WhenAll(_trackingProcesses.Select(process =>
                    HubProcessResult.WaitForOutputDrainAsync(process, TimeSpan.FromSeconds(5))));
                if (drained.Any(complete => !complete))
                {
                    _trackingCleanupPending = true;
                    AppendLog("Tracking processes exited, but their final output has not finished. Cleanup remains unverified; keep the Hub open and press Stop tracking again.");
                    return false;
                }
                _trackingCleanupPending = false;
                await FinishControllerRestorationAsync();
                gazeRestoreFailed = !_gazeRecoveryConfirmed && _trackingProcesses.Any(process =>
                    process.StartInfo.ArgumentList.Any(argument =>
                        argument.EndsWith("native-eye-local-branch-test.ps1", StringComparison.OrdinalIgnoreCase)));
                File.Delete(_stopFile);
                if (!ControllerCleanupUnconfirmed) File.Delete(ControllerStopFile);
                if (ControllerCleanupUnconfirmed)
                    AppendLog("Controller restoration remains unconfirmed. Other Qpro live processes stopped and native cheek values were restored. Keep controller input off; stop SteamVR, restart the headset and reopen the Hub before checking controller compatibility.");
                if (gazeRestoreFailed)
                    AppendLog("Qpro live processes stopped, but eye-model recovery was not confirmed. Open Settings > Recovery > Gaze recovery tools, choose Recover Qpro gaze and check Activity before starting gaze again.");
                else if (!ControllerCleanupUnconfirmed)
                    AppendLog("Tracking stopped. The foreground session released its VRChat outputs.");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            stopRequestFailed = true;
            AppendLog($"Stop request failed: {error.Message}");
            MessageBox.Show(this,
                "Qpro could not send the stop request. Check Activity, then close the camera preview with Q if it is open. Keep the Hub open until the tracking processes finish.",
                "Tracking could not stop cleanly", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            if (!_trackingCleanupPending) _trackingProcesses.RemoveAll(p => p.HasExited);
            if (!_trackingCleanupPending && _trackingProcesses.Count == 0) ReleaseFaceExtras();
            _stopping = false; _start.Enabled = true; _stop.Enabled = false;
            _runStatus.Text = stopRequestFailed ? "● Stop request failed — check Activity"
                : _trackingCleanupPending || _trackingProcesses.Count != 0 ? "● Waiting for tracking cleanup"
                : gazeRestoreFailed ? "● Eye-model restore unconfirmed — check Activity"
                : ControllerCleanupUnconfirmed ? "● Qpro stopped — controller cleanup needs attention"
                : "● Idle — Qpro live overrides off";
            _runStatus.ForeColor = _trackingProcesses.Count == 0 && !gazeRestoreFailed && !stopRequestFailed && !ControllerCleanupUnconfirmed ? Good : Warning;
            if (_trackingProcesses.Count == 0) ResetInferenceStatus();
            UpdateControlState();
            RequestNativeIdleRefresh();
        }
        return !stopRequestFailed && !gazeRestoreFailed && !ControllerCleanupUnconfirmed && !TrackingShutdownPending;
    }

    private Process StartManaged(string label, string script, params string[] arguments)
        => StartManaged(label, script, out _, arguments);

    private Process StartManaged(string label, string script, out Task<HubTrackingExitFeedback?> exitResult,
        params string[] arguments)
    {
        var start = PowerShellStart(script, arguments, hidden: true);
        return StartManagedProcess(label, start, out exitResult);
    }

    private Process StartManagedProcess(string label, ProcessStartInfo start, out Task<HubTrackingExitFeedback?> exitResult)
    {
        start.RedirectStandardOutput = true; start.RedirectStandardError = true;
        // Keep a parent pipe open so hand adapters also stop if the Hub exits.
        start.RedirectStandardInput = label == "Hand/controller input";
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        var completedResult = new TaskCompletionSource<HubTrackingExitFeedback?>(TaskCreationOptions.RunContinuationsAsynchronously);
        exitResult = completedResult.Task;
        var recentOutput = new System.Collections.Concurrent.ConcurrentQueue<string>();
        int userQuitObserved = 0;
        var outputClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errorClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controllerResult = label == "Hand/controller input" ? new HubControllerUtilityResult() : null;
        var controllerCompletion = controllerResult is null ? null : new TaskCompletionSource<HubControllerFeedback>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (controllerCompletion is not null)
        {
            _controllerProcess = process;
            _controllerRestoration = controllerCompletion.Task;
        }
        void ReportLine(string line)
        {
            if (line == HubTrackingExitFeedback.UserQuitMarker) Interlocked.Exchange(ref userQuitObserved, 1);
            try
            {
                // A queued UI callback must retain the actual pipe arrival
                // time; a busy window cannot make an old frame look fresh.
                var receivedAt = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                recentOutput.Enqueue(line.Length <= 4096 ? line : line[..4096] + " …");
                while (recentOutput.Count > 60) recentOutput.TryDequeue(out _);
                controllerResult?.Observe(line);
                PostProcessOutput(label, $"[{label}] {line}", () =>
                {
                    if (!_trackingProcesses.Contains(process)) return;
                    if (!process.HasExited) HandleInferenceStatusAtTime(label, line, receivedAt);
                    // Restoration reports remain relevant after process exit;
                    // readiness output must not reactivate a stopped session.
                    if (!process.HasExited || line.StartsWith(HubControllerFeedback.CleanupPrefix, StringComparison.Ordinal))
                        ObserveControllerInput(label, line);
                });
                if (label == "Independent gaze" && line.StartsWith("GAZE_STREAM_READY ", StringComparison.Ordinal))
                    _gazeStartupSignal?.TrySetResult(true);
                if (label == "Independent gaze") ObserveGazeRecovery(line, allowNoSession: false);
            }
            catch (Exception error)
            {
                AppendLog($"[{label}] Output handling failed: {error}");
                PostProcessUpdate(label, () => SetActionFeedback(label + " output needs attention",
                    error.Message, "Copy diagnostics and check the Activity output before relying on tracking.", true));
            }
        }
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) ReportLine(e.Data); else outputClosed.TrySetResult(); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) ReportLine(e.Data); else errorClosed.TrySetResult(); };
        process.Exited += async (_, _) =>
        {
            var exitedDuringStartup = _starting;
            if (label == "Independent gaze") _gazeStartupSignal?.TrySetResult(false);
            var stopWasRequested = _stopping || _trackingCleanupPending || _closingInProgress ||
                _startCancellation?.IsCancellationRequested == true;
            int exitCode;
            try { exitCode = process.ExitCode; }
            catch (Exception error)
            {
                AppendLog($"[{label}] Exit status could not be read: {error.Message}");
                completedResult.TrySetResult(new(label + " exit status is unverified", "The worker's exit status could not be read.",
                    "Review Activity and finish Stop tracking before retrying.", true));
                controllerCompletion?.TrySetResult(controllerResult!.CompleteRestoration(false));
                return;
            }
            var outputDrained = true;
            if (label is "Camera tracking" or "Pupil tracking" or "Hand/controller input")
            {
                // Exited can arrive before the final stderr callbacks. Drain
                // asynchronously so the summary uses the actual failure, while
                // a descendant holding a pipe cannot keep the Hub waiting.
                try { outputDrained = await HubProcessResult.WaitForOutputDrainAsync(outputClosed.Task, errorClosed.Task, TimeSpan.FromSeconds(5)); }
                catch (Exception error)
                {
                    outputDrained = false;
                    AppendLog($"[{label}] Output could not finish draining: {error.Message}");
                }
            }
            // Publish before posting UI feedback: a startup failure must retain
            // its own drained result even when Stop subsequently removes it.
            var finalOutput = string.Join("\n", recentOutput);
            if (Volatile.Read(ref userQuitObserved) != 0) finalOutput += "\n" + HubTrackingExitFeedback.UserQuitMarker;
            var userQuit = HubTrackingExitFeedback.IsUserQuit(label, exitCode, outputDrained, finalOutput);
            completedResult.TrySetResult(HubTrackingExitFeedback.Complete(label, exitCode, false,
                outputDrained, finalOutput));
            var controllerRestoration = controllerResult?.CompleteRestoration(outputDrained);
            if (controllerRestoration is not null) controllerCompletion!.TrySetResult(controllerRestoration);
            PostProcessUpdate(label, () =>
            {
                    AppendLog($"[{label}] exited with code {exitCode}.");
                    // A delayed EOF callback from a previous session may arrive
                    // after Stop has removed it. Keep the log without replacing
                    // a new session's status or result.
                    if (!_trackingProcesses.Contains(process)) return;
                    if (_trackingStopAlert.TryNotify(true,
                        userQuit || stopWasRequested || _stopping || _trackingCleanupPending || _closingInProgress ||
                        _startCancellation?.IsCancellationRequested == true,
                        exitedDuringStartup || _starting) && _trackingStopSound.Checked)
                        PlaySfx("warning.wav");
                    if (label is "Camera tracking" or "Pupil tracking")
                    {
                        _cameraFaceWorkerExited = true;
                        UpdateDirectFaceAdjustments();
                        if (_trackingHealth.Running)
                        {
                            _trackingHealth.CameraExited(exitCode != 0 && !stopWasRequested);
                            _cameraInputReady = false;
                            RefreshTrackingHealth();
                        }
                    }
                    if (controllerRestoration is not null)
                    {
                        CompleteControllerInputExit(process, controllerRestoration, stopWasRequested || _stopping || _closingInProgress);
                        return;
                    }
                    if (label == "Independent gaze" && !stopWasRequested && !_stopping && !_closingInProgress)
                    {
                        if (!_gazeStartupInProgress && !_gazeFailureHandled)
                            _ = DisableFailedGazeAsync($"The independent-gaze process stopped with code {exitCode}.");
                        UpdateControlState();
                        return;
                    }
                    if (!stopWasRequested && !_stopping)
                    {
                        _runStatus.Text = userQuit ? $"● {label} stopped by you" : $"● {label} stopped — check Activity";
                        _runStatus.ForeColor = userQuit ? Muted : Warning;
                        if (label == "Camera tracking") SetStatus(_inferenceStatus, StatusKind.Warning, "Stopped");
                        if (_pupil.Checked && label is ("Camera tracking" or "Pupil tracking")) SetStatus(_pupilStatus, StatusKind.Warning, "Stopped");
                        if (label is "Camera tracking" or "Pupil tracking")
                        {
                            var feedback = HubTrackingExitFeedback.Complete(label, exitCode,
                                _closingInProgress || _trackingCleanupPending || _startCancellation?.IsCancellationRequested == true,
                                outputDrained, finalOutput);
                            if (feedback is not null)
                                SetActionFeedback(feedback.Title, feedback.Detail, feedback.NextStep, feedback.IsError,
                                    feedback.IsError ? ActivitySeverity.Error : userQuit ? ActivitySeverity.Normal : ActivitySeverity.Warning);
                        }
                    }
                    UpdateControlState();
            });
        };
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"Could not start {label}.");
            // Track it before attaching readers: if a reader fails, the caller's
            // Stop path must still request this child's headset cleanup.
            _trackingProcesses.Add(process);
            if ((label is "Camera tracking" or "Pupil tracking") && !_trackingHealth.Running)
                BeginTrackingHealth();
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            AppendLog($"Starting {label}…");
            return process;
        }
        catch
        {
            if (!_trackingProcesses.Contains(process))
            {
                if (ReferenceEquals(_controllerProcess, process))
                {
                    _controllerProcess = null;
                    _controllerRestoration = null;
                }
                process.Dispose();
            }
            throw;
        }
    }

    private async Task DisableFailedGazeAsync(string reason)
    {
        if (_gazeFailureHandled || _stopping || _closingInProgress || IsDisposed || Disposing) return;
        _gazeRecoveryRunning = true;
        _gazeRecoveryConfirmed = false;
        _gazeFailureHandled = true;
        _gaze.Checked = false;
        UpdateDirectFaceAdjustments();
        AppendLog($"Independent Eye Gaze disabled automatically: {reason}");
        AppendLog("Tongue and pupil tracking will continue if selected. Checking that the temporary eye model was removed…");
        _runStatus.Text = "● Independent gaze disabled — checking stock eye model";
        _runStatus.ForeColor = Warning;
        UpdateControlState();
        try
        {
            var start = PowerShellStart("native-eye-local-branch-test.ps1", ["-RestoreIfActive"], hidden: true);
            var result = await HubProcessResult.RunAsync(start, TimeSpan.FromSeconds(35));
            foreach (var line in result.Diagnostics.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                AppendLog("[Independent gaze recovery] " + line);
                if (!result.TimedOut && result.CleanupError is null) ObserveGazeRecovery(line, allowNoSession: true);
            }
            if (result.TimedOut) throw new TimeoutException("The stock eye-model recovery check timed out; restoration remains unconfirmed.");
            if (result.CleanupError is not null) throw new InvalidOperationException(result.CleanupError);
            if (result.ExitCode != 0) throw new InvalidOperationException($"Stock eye-model recovery failed with code {result.ExitCode}.");
            if (!_gazeRecoveryConfirmed) throw new InvalidOperationException("The recovery script did not confirm the Qpro session state.");
            if (_stopping || IsDisposed || Disposing || (_starting && _startCancellation?.IsCancellationRequested == true)) return;
            _runStatus.Text = _trackingProcesses.Any(p => !p.HasExited)
                ? "● Independent gaze disabled — other tracking continues"
                : "● Independent gaze disabled — Qpro recovery checked";
        }
        catch (Exception error)
        {
            _gazeRecoveryConfirmed = false;
            AppendLog("Independent gaze recovery needs attention: " + error.Message);
            if (_stopping || IsDisposed || Disposing || (_starting && _startCancellation?.IsCancellationRequested == true)) return;
            _runStatus.Text = "● Independent gaze disabled — check eye-model recovery in Activity";
        }
        finally
        {
            _gazeRecoveryRunning = false;
            UpdateControlState();
        }
        _runStatus.ForeColor = Warning;
        UpdateControlState();
    }

    private void ObserveGazeRecovery(string line, bool allowNoSession)
    {
        if (line == "QPRO_GAZE_SESSION applied" || line == "QPRO_GAZE_RECOVERY unconfirmed")
            _gazeRecoveryConfirmed = false;
        else if (line == "QPRO_GAZE_RECOVERY restored" || allowNoSession && line == "QPRO_GAZE_RECOVERY none")
            _gazeRecoveryConfirmed = true;
    }

    private async Task RecoverGazeAsync()
    {
        if (_previewOnly || UtilityActionIsBusy()) return;
        _gazeRecoveryConfirmed = false;
        _gazeRecoveryRunning = true;
        UpdateControlState();
        try
        {
            var succeeded = await RunUtilityAsync("Qpro gaze recovery", "native-eye-local-branch-test.ps1", "-RestoreIfActive");
            CompleteGazeStatusRecovery(succeeded);
            _runStatus.Text = succeeded ? "● Idle — Qpro gaze recovery checked" : "● Gaze recovery unconfirmed — check Activity";
            _runStatus.ForeColor = succeeded ? Good : Warning;
        }
        finally { _gazeRecoveryRunning = false; UpdateControlState(); }
    }

    private async Task InspectGazeAsync()
    {
        if (_previewOnly || UtilityActionIsBusy()) return;
        _gazeInspectionConfirmed = false;
        _gazeInspectionResult = null;
        var succeeded = await RunUtilityAsync("Gaze setup check", "native-eye-local-branch-test.ps1", "-InspectOnly");
        var result = _gazeInspectionResult;
        if (succeeded && result is not null) RememberGazeInspection(result);
        if (succeeded && result is { HasActiveMagiskGaze: true, NeedsAttention: false })
            SetActionFeedback("Magisk gaze module detected", "The optional gaze check found an active Magisk gaze module.",
                "Leave Independent Eye Gaze off in the Hub. Skip Check gaze setup and Prepare gaze; choose your other features on Facial tracking.",
                severity: ActivitySeverity.Normal);
        MessageBox.Show(this, succeeded && result is not null ? result.PopupText() : HubGazeInspection.FailedPopupText,
            "Gaze setup result", MessageBoxButtons.OK,
            succeeded && result is { NeedsAttention: false } ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    private async Task ResetLegacyGazeAsync()
    {
        if (_previewOnly || UtilityActionIsBusy()) return;
        if (MessageBox.Show(this,
            "Use this only for an older Qpro session without a recovery record. It chooses the normal, nonexperimental eye-model selection and briefly restarts headset tracking.\n\n" +
            "An active Magisk gaze module or an unverified model overlay blocks this reset. Disable the gaze module in Magisk and reboot first if you want ordinary headset tracking.\n\n" +
            "This does not uninstall the Qpro PC module or verify every factory setting. Continue?",
            "Reset legacy gaze", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        _legacyGazeResetConfirmed = false;
        var succeeded = await RunUtilityAsync("Legacy gaze reset", "native-eye-local-branch-test.ps1", "-ResetLegacySelection", "-ConfirmLegacyReset");
        if (succeeded) _gaze.Checked = false;
        CompleteGazeStatusRecovery(succeeded);
        _runStatus.Text = succeeded ? "● Normal gaze selection checked" : "● Legacy gaze reset unconfirmed — check Activity";
        _runStatus.ForeColor = succeeded ? Good : Warning;
    }

    private void ResetInferenceStatus()
    {
        StopTrackingHealth();
        SetStatus(_inferenceStatus, StatusKind.Warning, "Idle");
        SetStatus(_pupilStatus, StatusKind.Warning, "Idle");
    }

    private void HandleInferenceStatus(string label, string line)
        => HandleInferenceStatusAtTime(label, line, null);

    private void HandleInferenceStatusAtTime(string label, string line, double? receivedAt)
    {
        if (label is not ("Camera tracking" or "Pupil tracking")) return;
        if (IsDisposed || Disposing || _stopping) return;
        if (InvokeRequired) { PostProcessUpdate(label, () => HandleInferenceStatusAtTime(label, line, receivedAt)); return; }

        if (_trackingHealth.Observe(line, receivedAt)) RequestTrackingHealthRefresh();
    }

    private async Task<bool> RunUtilityAsync(string label, string script, params string[] args)
    {
        if (_closingInProgress) return false;
        if (_starting || _stopping)
        {
            SetActionFeedback(label + " is waiting", "Tracking startup or cleanup is still running.", "Wait for it to finish, then retry this action.");
            return false;
        }
        if (_utilityActionRunning)
        {
            AppendLog($"{label} was not started because another setup, capture, or training action is running.");
            return false;
        }
        if (_trackingCleanupPending || LiveTrackingRunning) { MessageBox.Show(this, "Stop live tracking and finish its cleanup before starting this action."); return false; }
        var recentOutput = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var acceptingProgress = 1;
        var isControllerUtility = script.Equals("controller-input.ps1", StringComparison.OrdinalIgnoreCase);
        var isControllerCompatibility = isControllerUtility && args.Length >= 2 &&
            args[0].Equals("-Action", StringComparison.OrdinalIgnoreCase) && args[1].Equals("check", StringComparison.OrdinalIgnoreCase);
        var controllerResult = isControllerUtility ? new HubControllerUtilityResult() : null;
        var setupResult = HubSetupResult.Create(script, args);
        _utilityActionRunning = true;
        UpdateControlState();
        try
        {
            AppendLog($"Starting {label}…");
            SetActionFeedback("Starting " + label, "Launching the bundled helper and waiting for progress.", "Keep the Hub open. Activity will report the current step and any failure.");
            var isRuntimeSetup = script.Equals("setup-runtime.ps1", StringComparison.OrdinalIgnoreCase);
            var isGazeRecovery = script.Equals("native-eye-local-branch-test.ps1", StringComparison.OrdinalIgnoreCase) &&
                args.Contains("-RestoreIfActive", StringComparer.OrdinalIgnoreCase);
            var isGazeInspection = script.Equals("native-eye-local-branch-test.ps1", StringComparison.OrdinalIgnoreCase) &&
                args.Contains("-InspectOnly", StringComparer.OrdinalIgnoreCase);
            var isLegacyGazeReset = script.Equals("native-eye-local-branch-test.ps1", StringComparison.OrdinalIgnoreCase) &&
                args.Contains("-ResetLegacySelection", StringComparer.OrdinalIgnoreCase);
            if (isRuntimeSetup)
                AppendLog($"[PC runtime setup] Launching bundled setup script from {Path.Combine(_root, script)}. Keep the Hub open; it will report when PowerShell or a download is still running.");
            var start = PowerShellStart(script, args, hidden: true);
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            process.Exited += (_, _) => exited.TrySetResult();
            var startedAt = DateTime.UtcNow;
            var lastOutputTicks = startedAt.Ticks;
            var outputLineCount = 0;
            Exception? outputFailure = null;
            void ReportProcessLine(string line)
            {
                try { ObserveProcessLine(line); }
                catch (Exception error)
                {
                    Interlocked.CompareExchange(ref outputFailure, error, null);
                    AppendLog($"[{label}] Output handling failed: {error}");
                }
            }
            void ObserveProcessLine(string line)
            {
                Interlocked.Exchange(ref lastOutputTicks, DateTime.UtcNow.Ticks);
                Interlocked.Increment(ref outputLineCount);
                recentOutput.Enqueue(line);
                while (recentOutput.Count > 60) recentOutput.TryDequeue(out _);
                if (Volatile.Read(ref acceptingProgress) == 0) { AppendLog($"[{label}] {line}"); return; }
                controllerResult?.Observe(line);
                setupResult?.Observe(line);
                PostProcessOutput(label, $"[{label}] {line}", () =>
                {
                    // Posted progress may arrive after the final result. It must
                    // not turn a completed or failed action back into "running".
                    if (Volatile.Read(ref acceptingProgress) == 0) return;
                    if ((isRuntimeSetup || script.Equals("Install-QproRocm.ps1", StringComparison.OrdinalIgnoreCase)) &&
                        Regex.IsMatch(line, @"^(Checking|Installing|Downloading|Verifying|Selected|Discrete|PC runtime|ROCm|NVIDIA GPU|AMD GPU|Existing shared)", RegexOptions.IgnoreCase))
                        SetActionFeedback(label + " is running", line.Length <= 240 ? line : line[..237] + "…", "Wait for the final checks. The environment is ready only when setup confirms success.");
                    if (!isControllerCompatibility) ObserveControllerInput(label, line);
                    HandleTrainingProgress(label, line);
                });
                if (isGazeRecovery) ObserveGazeRecovery(line, allowNoSession: true);
                if (isGazeInspection && line.StartsWith(HubGazeInspection.Prefix, StringComparison.Ordinal))
                    _gazeInspectionResult = HubGazeInspection.ParseLine(line);
                if (isGazeInspection && line == "QPRO_GAZE_INSPECTION complete") _gazeInspectionConfirmed = true;
                if (isLegacyGazeReset && line == "QPRO_GAZE_LEGACY_RESET complete") _legacyGazeResetConfirmed = true;
            }
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) ReportProcessLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) ReportProcessLine(e.Data); };
            if (!process.Start()) throw new InvalidOperationException($"Could not start {label}. See Activity for details.");
            if (isRuntimeSetup)
                AppendLog($"[PC runtime setup] PowerShell launched (PID {process.Id}). Waiting for the script's first progress message…");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var exitTask = exited.Task;
            if (isRuntimeSetup)
            {
                var startupWarningShown = false;
                while (!exitTask.IsCompleted)
                {
                    await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(15)));
                    if (exitTask.IsCompleted) break;
                    var now = DateTime.UtcNow;
                    var quietFor = now - new DateTime(Interlocked.Read(ref lastOutputTicks), DateTimeKind.Utc);
                    if (quietFor.TotalSeconds < 15) continue;
                    var elapsed = now - startedAt;
                    var stage = Interlocked.CompareExchange(ref outputLineCount, 0, 0) == 0
                        ? "The setup script has not printed its first message yet."
                        : "No new setup output has arrived.";
                    AppendLog($"[PC runtime setup] Still running after {elapsed.TotalSeconds:0} seconds (PowerShell PID {process.Id}); {stage} Last output was {quietFor.TotalSeconds:0} seconds ago.");
                    SetActionFeedback("PC runtime setup is still running", $"Elapsed: {elapsed.TotalSeconds:0} seconds. {stage} Last progress: {quietFor.TotalSeconds:0} seconds ago.", "Keep the Hub open. If it stays silent, check Windows Security and copy diagnostics.");
                    if (!startupWarningShown && elapsed.TotalMinutes >= 1 && Interlocked.CompareExchange(ref outputLineCount, 0, 0) == 0)
                    {
                        startupWarningShown = true;
                        AppendLog("[PC runtime setup] PowerShell is open but the setup script has not begun reporting. This can indicate a blocked PowerShell startup. Keep this Activity log and check Windows Security or other security software for a blocked powershell.exe process.");
                    }
                }
            }
            await exitTask;
            // Drain callbacks asynchronously with a separate deadline after the
            // helper exits; a descendant retaining a pipe must not hang the Hub.
            var outputDrained = await HubProcessResult.WaitForOutputDrainAsync(process, TimeSpan.FromSeconds(5));
            Interlocked.Exchange(ref acceptingProgress, 0);
            if (!outputDrained)
                throw new InvalidOperationException("The helper exited, but its output did not finish. Its result remains unverified; check Activity before retrying.");
            if (outputFailure is not null)
                throw new InvalidOperationException("The helper output could not be read completely; its result remains unverified.", outputFailure);
            AppendLog($"{label} finished with code {process.ExitCode}{(isRuntimeSetup ? $" after {(DateTime.UtcNow - startedAt).TotalSeconds:0} seconds" : string.Empty)}.");
            if (isRuntimeSetup && Interlocked.CompareExchange(ref outputLineCount, 0, 0) == 0)
                AppendLog("[PC runtime setup] PowerShell exited without any script output. Check that the complete release ZIP was extracted, then share this Activity log and any Windows Security alert.");
            var controllerFeedback = controllerResult?.Complete(isControllerCompatibility, process.ExitCode);
            if (controllerFeedback?.IsError == true)
            {
                ShowControllerFeedback(controllerFeedback);
                AppendLog($"{label} needs attention: {controllerFeedback.Detail}");
                return false;
            }
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{label} failed with code {process.ExitCode}. See Activity for the exact error and suggested fix.");
            if (setupResult?.Failure() is string setupFailure)
                throw new InvalidOperationException(setupFailure);
            if (script.Equals("uninstall-vrcft-eye-bridge.ps1", StringComparison.OrdinalIgnoreCase) && BridgeInstalled())
                throw new InvalidOperationException("A Qpro module is still installed after the uninstall helper completed. Close VRCFaceTracking and retry.");
            if (isControllerUtility && !isControllerCompatibility && setupResult is not null)
            {
                var uninstall = args.Contains("uninstall", StringComparer.OrdinalIgnoreCase);
                if (uninstall ? Directory.Exists(ControllerAddonRoot) :
                    !File.Exists(Path.Combine(ControllerComponentsRoot, "ready.json")) || !File.Exists(Path.Combine(ControllerAddonRoot, "qpro-owner.json")))
                    throw new InvalidOperationException("The controller helper reported completion, but its installed files did not match the result. Check Activity and repair the optional components.");
            }
            if (isGazeRecovery && !_gazeRecoveryConfirmed)
                throw new InvalidOperationException("The recovery script did not confirm the Qpro session state. Check Activity before starting independent gaze.");
            if (isGazeInspection && !_gazeInspectionConfirmed || isLegacyGazeReset && !_legacyGazeResetConfirmed)
                throw new InvalidOperationException("The gaze action did not confirm its result. Check Activity before restarting gaze.");
            if (isGazeInspection && _gazeInspectionResult is null)
                throw new InvalidOperationException("The gaze setup result was incomplete. Re-extract the complete ZIP and retry Check gaze setup.");
            if (label == StockRestoreTitle)
                UpdateSetupStepStyles();
            else
            {
                ReloadProfiles();
                // The wireless connection script already verifies ADB and Magisk root.
                if (label != "Connect wireless Quest") await RefreshStatusAsync();
            }
            if (controllerFeedback is not null) ShowControllerFeedback(controllerFeedback);
            else if (label == StockRestoreTitle && setupResult?.UninstalledModuleCounts is { } counts)
            {
                var detail = StockRestoreSummary(counts.Removed, counts.Restored);
                AppendLog(detail);
                SetActionFeedback("VRCFaceTracking module reset complete", detail, StockRestoreNext);
            }
            else SetActionFeedback(label + " completed", "The helper exited successfully and its required result checks passed.", "Continue setup or choose your features on Facial tracking.");
            return true;
        }
        catch (Exception error)
        {
            AppendLog($"{label} failed: {error.Message}");
            var failure = HubActionFailure.Explain(label, error.Message, string.Join("\n", recentOutput));
            SetActionFeedback(failure.Title, failure.Detail, failure.NextStep, true);
            if (label == "Connect wireless Quest")
                MessageBox.Show(this,
                    "The Quest did not connect over wireless ADB. Check its current Wi-Fi IP and port, keep the headset awake, and allow Shell / ADB Shell in Magisk if prompted. See Activity for the exact error.",
                    "Quest connection failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else if (!(script.Equals("native-eye-local-branch-test.ps1", StringComparison.OrdinalIgnoreCase) &&
                args.Contains("-InspectOnly", StringComparer.OrdinalIgnoreCase)))
                MessageBox.Show(this, failure.Detail + "\n\nNext: " + failure.NextStep + "\n\nOpen Activity for the detailed log.", failure.Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref acceptingProgress, 0);
            _utilityActionRunning = false;
            UpdateControlState();
        }
    }

    private void BeginTrainingProgress(TongueDatasetKind kind)
    {
        _trainingProgressContainer.Visible = true;
        _trainingStage = 0;
        _trainingStageCount = 2;
        _trainingProgress.Value = 1;
        _trainingProgressStatus.Text = $"Preparing the selected {kind.ToString().ToLowerInvariant()} dataset…";
        _trainingProgressStatus.ForeColor = Warning;
    }

    private void HandleTrainingProgress(string label, string line)
    {
        if (!label.Contains("training", StringComparison.OrdinalIgnoreCase)) return;
        if (IsDisposed || Disposing) return;
        if (InvokeRequired) { PostProcessUpdate(label, () => HandleTrainingProgress(label, line)); return; }

        if (line.Contains("TRAIN_STATUS phase=preparing", StringComparison.Ordinal))
        {
            _trainingProgress.Value = 2;
            _trainingProgressStatus.Text = "Preparing and validating the selected stereo stills…";
            _trainingProgressStatus.ForeColor = Warning;
            return;
        }
        var deviceMatch = Regex.Match(line, @"TRAIN_DEVICE device=(?<device>\S+) batch=(?<batch>\d+)");
        if (deviceMatch.Success)
        {
            var device = deviceMatch.Groups["device"].Value;
            _trainingProgress.Value = Math.Max(_trainingProgress.Value, 5);
            _trainingProgressStatus.Text = device == "cpu"
                ? "CPU fallback active — training is working but slower. GPU owners can verify acceleration in First-time setup afterward."
                : "GPU acceleration active — beginning model training…";
            _trainingProgressStatus.ForeColor = device == "cpu" ? Warning : Good;
            return;
        }
        if (HubTrainingProgress.TryStage(line, out var trainingStage) && trainingStage is not null)
        {
            _trainingStage = trainingStage.Index;
            _trainingStageCount = trainingStage.Total;
            _trainingProgressStatus.Text = $"Training {trainingStage.Name} checkpoint · stage {_trainingStage} of {_trainingStageCount} · 0/{trainingStage.Epochs} epochs";
            _trainingProgressStatus.ForeColor = trainingStage.Device == "cpu" ? Warning : Good;
            _trainingProgress.Value = Math.Clamp((int)Math.Round(5 + 94.0 * (_trainingStage - 1) / _trainingStageCount), 1, 99);
            return;
        }
        if (!HubTrainingProgress.TryEpoch(line, out var epoch) || epoch is null) return;
        var current = epoch.Current;
        var total = epoch.Total;
        var stage = Math.Max(1, _trainingStage);
        var overall = 5 + 94.0 * ((stage - 1) + Math.Clamp((double)current / total, 0, 1)) / Math.Max(1, _trainingStageCount);
        _trainingProgress.Value = Math.Clamp((int)Math.Round(overall), 1, 99);
        _trainingProgressStatus.Text = $"Training {epoch.Focus} checkpoint · stage {stage} of {_trainingStageCount} · {current}/{total} epochs · {_trainingProgress.Value}%";
    }

    private void FinishTrainingProgress(bool succeeded)
    {
        _trainingProgress.Value = succeeded ? 100 : 0;
        _trainingProgressStatus.Text = succeeded
            ? "Training complete — the new model is ready in the model manager."
            : "Training stopped or failed — review Activity for the exact cause.";
        _trainingProgressStatus.ForeColor = succeeded ? Good : Bad;
    }
}
