using System.Text.RegularExpressions;

namespace QproFaceTracking.Hub;

internal sealed record HubActionFailure(string Title, string Detail, string NextStep)
{
    internal static HubActionFailure Explain(string action, string error, string output)
    {
        // An expected first-install package check must not become the diagnosis
        // of a later download failure. Final verification keeps its full errors.
        var evidence = error + "\n" + string.Join("\n", output.Split('\n').Where(line =>
            !line.StartsWith("WARNING: Existing ROCm packages need installation or repair:", StringComparison.Ordinal)));
        bool Has(string text) => evidence.Contains(text, StringComparison.OrdinalIgnoreCase);
        bool Matches(string pattern) => Regex.IsMatch(evidence, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (Has("debugging authorization") || Matches(@"\b(?:device|headset|Quest(?: Pro)?|adb(?:\.exe)?)\b[^\r\n]{0,100}\bunauthorized\b|\tunauthorized\b"))
            return new("Headset permission is needed", "ADB has not been authorized by the headset.", "Put on the headset, allow USB debugging, then reconnect and retry.");
        if (Has("root access was not granted") || Has("Grant Magisk Superuser access") ||
            Has("could not verify Magisk root") || Has("Superuser permission denied"))
            return new("Headset root access is needed", "Qpro could not verify Magisk root permission.", "Open Magisk, allow Shell / ADB Shell Superuser access, and retry with the headset awake.");
        if (Has("SHARED_MEMORY_FAILED"))
            return new("The headset camera buffer could not open", "The camera relay stopped while preparing its shared buffer. Activity includes the permission or file error from the headset.",
                "Stop tracking, reboot the Quest Pro, then reconnect and allow Shell / ADB Shell in Magisk. If it repeats, send Copy diagnostics and QproRuntime\\questpro-live-relay.txt from this app folder.");
        if (Has("An active Magisk gaze module was found") || Has("Another headset gaze method is enabled in Magisk"))
            return new("Another gaze method is already active", "The Magisk gaze method conflicts with the Hub's temporary gaze method. This action stopped before changing headset tracking.",
                "Leave Independent Eye Gaze off in the Hub. Skip Check gaze setup and Prepare gaze, then test eye movement on your VRChat avatar. To use the Hub method, disable the Magisk gaze module and reboot first.");
        var unsupportedHands = Has("Controller ABI") || Has("no validated hand profile");
        if (!unsupportedHands && (Has("Enable headset hand tracking") ||
            Matches(@"could not verify (?:hand_tracking_enabled|multimodal_hands_and_controllers_enabled)|Could not read one supported current-user value for (?:hand_tracking_enabled|multimodal_hands_and_controllers_enabled|simultaneous_hands_and_controllers_mode)|Headset current-user setting simultaneous_hands_and_controllers_mode must be 1")))
            return new("Hand/controller settings could not be verified", "Qpro could not confirm the headset settings needed for simultaneous hands and controllers. This result does not establish that the tracking adapter is unsupported.",
                "Check the headset connection and root access. Turn on Automatically switch between controllers and hands in Quest Hands & Eyes and Simultaneous Hands & Controllers in Singularity. Reconnect Virtual Desktop and check compatibility again. Live optical input and adapter checks still need to pass.");
        if (Has("Unsupported tracking-engine") || Has("validated eye profile") || unsupportedHands || Has("HANDS_INCOMPATIBLE"))
            return new(action + " is not compatible with this version", "The exact runtime version or engine has not passed this feature's compatibility checks.", "Keep this feature off and copy diagnostics with the exact build. Other tracking features have their own checks.");
        if (Has("This prepared tongue cache uses an older native TongueOut mapping"))
            return new("The training cache needs to be refreshed", "The prepared capture uses an older native tongue mapping. Existing trained checkpoints remain usable.",
                "Keep the original .qpcap, .qplabel.jsonl and .qpsession.json files, then retry training in the Hub to rebuild the cache. For command-line training, rerun the matching prepare_tongue_stills.py or prepare_tongue_training.py command.");
        if (Has("The factory TongueOut layout is ambiguous"))
            return new("The recording's streaming source is unknown", "This older label file does not identify whether Virtual Desktop or Steam Link supplied its factory reference.",
                "Identify the streaming app used for that recording. For command-line preparation, rebuild its cache with --tracking-source VirtualDesktop or --tracking-source SteamLink accordingly. If the source is unknown, choose your streaming app in the Hub and make a new capture. Keep the original recording.");
        if (Has("The native tongue source override conflicts with the recorded trackingSource"))
            return new("The training source does not match the recording", "The requested source override differs from the streaming app saved with the capture.",
                "Correct or omit the command-line --tracking-source override, then prepare the capture again using its recorded streaming app. Keep the original capture and labels.");
        if (Has("The alternate Virtual Desktop tongue layout needs the full 70-channel factory schema"))
            return new("The capture's factory reference is incomplete", "This Virtual Desktop recording lacks the full factory expression data needed to interpret its tongue reference.",
                "Select Virtual Desktop as your streaming app in Qpro, enable forwarding of eye and face tracking to the PC, and make a new capture. Keep existing recordings and trained models.");
        // A repair instruction is not proof that the app is open. Module
        // preflight errors also say to close VRCFT before reinstalling.
        if (Has("packaged Qpro module is missing or unreadable"))
            return new("A required app file is missing", "The module supplied with this app could not be read.", "Extract the entire ready-to-run release ZIP into a new folder, keeping your models and captures, then retry.");
        var installingBackup = action.Equals("Install backup module", StringComparison.OrdinalIgnoreCase);
        var installingSourceModule = installingBackup || action.Equals("Install Virtual Desktop module", StringComparison.OrdinalIgnoreCase) ||
            action.Equals("Install Steam Link module", StringComparison.OrdinalIgnoreCase);
        if (Has("Automatic module backup and recovery require CustomLibs and Qpro's recovery folder on the same drive") &&
            Has("No installed module files were changed") && !Has("Rollback needs attention"))
            return new("Module storage needs manual review",
                "The module and recovery folders are on different drives. Automatic switching stopped before changing installed modules.",
                "Keep the existing modules installed. Copy diagnostics so this redirected folder layout can be checked before using automatic switching.");
        if (installingSourceModule &&
            Matches(@"Another\s+Virtual\s+Desktop\s+or\s+Steam\s+Link\s+(?:face\s+)?module\s+is\s+installed\s+at\b") &&
            Matches(@"Qpro\s+left\s+those\s+files\s+unchanged\b") &&
            !Has("Installing the Qpro ") && !Has("Rollback needs attention") && !Has("Recovery copies:"))
            return new(Has("identity could not be verified for automatic backup") ? "Source module needs manual review" : "Another face-tracking module is installed",
                Has("identity could not be verified for automatic backup")
                    ? "Qpro could not verify one existing source module for automatic backup. The new Qpro module was not installed, and existing module files were left unchanged."
                    : "An existing Virtual Desktop or Steam Link module is blocking installation. The new Qpro module was not installed, and existing module files were left unchanged.",
                "Open VRCFaceTracking and uninstall the other Virtual Desktop or Steam Link module from its module list. Close VRCFaceTracking and wait for its module helper to exit, then " +
                (installingBackup ? "select Install Qpro backup module" : "retry " + action) + ". Reopen VRCFaceTracking after installation.");
        if (Has("module was not found") || Has("module is not installed") || Has("module card needs repair") ||
            Has("selected module folder has no readable Qpro DLL") || Has("installed Qpro DLL differs") ||
            Has("module folder contains an unexpected DLL") || Has("only installed Qpro module") ||
            Has("alternate or legacy Qpro module slot") || Has("alternate or legacy module slot") ||
            Has("More than one Qpro DLL is installed") || Has("installed Qpro module uses"))
            return new("The Qpro module needs installation or repair", "Companion could not verify the installed module for the selected streaming app.",
                "Close VRCFaceTracking and its module helper. In First-time setup, choose VRCFaceTracking backup and your streaming app, then select Install Qpro backup module. Reopen VRCFaceTracking after installation.");
        if (Has("Close VRCFaceTracking and wait") || Has("VRCFaceTracking is still open") ||
            Has("VRCFaceTracking must be closed"))
            return new("VRCFaceTracking is still open", "Its loaded module cannot be replaced safely while the app or module helper is running.", "Close VRCFaceTracking and wait for its module helper to exit, then retry.");
        if (Has("saved-module recovery needs attention"))
            return new("Qpro removed; saved module needs attention", "The Qpro module was removed, but an official module backup could not be restored. Existing modules and recovery copies were preserved.", "Review the recovery path in Activity, then install or repair the official module through VRCFaceTracking before using that source.");
        if (Has("Controller removal failed"))
            return new("Controller removal needs attention", "Controller removal could not be completed. The Activity log states whether the original files were restored or kept in a recovery folder.", "Keep SteamVR closed. Review the recovery path in Activity and repair the controller add-on before using controller input.");
        if (Has("Close SteamVR before installing") || Has("SteamVR is still open") || Has("SteamVR must be closed"))
            return new("SteamVR is still open", "The controller add-on cannot be changed safely while SteamVR is running.", "Close SteamVR, wait for it to exit, then retry.");
        if (Has("UnauthorizedAccessException") || Has("WinError 5]") || Has("Access to the path") && Has("is denied"))
            return new("Windows denied file access", "Companion could not read or change a file needed for this action.",
                "Close apps using the file and check the folder permissions shown in Activity. If the release is in a protected folder, extract a fresh copy to a folder you can write to.");
        if (Matches(@"\b(?:HTTP(?:/\d(?:\.\d)?)?(?: Error)?\s*[:(]?\s*401|401\s*(?:[:(-]\s*)?Unauthorized)\b"))
            return new("The download was refused", "The server returned HTTP 401 while Companion was requesting a file.",
                "Check the download address in Activity and whether your network requires a sign-in. Retry the update once you have access.");
        if (Has("WinError 206") || Has("filename or extension is too long") || Has("path-length failure"))
            return new("A Windows file path is too long", "Windows could not create a required library file at this location.", "Retry ROCm using a short Qpro-only storage folder. Existing captures and environments should be kept.");
        if (Has("DLL load failed") || Has("WinError 126") || Has("WinError 1114") || Has("Windows native dependency could not load"))
            return new("A required Windows library could not load", "The runtime import failed. This is not evidence that the headset or model is incompatible.", "Install or repair Microsoft's Visual C++ x64 runtime, then retry Install runtime. Copy diagnostics if it repeats.");
        var missingModule = Regex.Match(evidence, @"ModuleNotFoundError:\s*(?:No module named\s+)?['""]?(?<name>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (missingModule.Success)
        {
            var name = missingModule.Groups["name"].Value.Split('.')[0];
            if (name is "torch" or "torchgen" or "torchvision" or "torchaudio" or "cv2" or "numpy" or "frida")
            {
                var recovery = name == "frida"
                    ? "Close SteamVR and reinstall the controller components in Settings > Optional features > Hands setup and uninstall."
                    : action.Contains("ROCm", StringComparison.OrdinalIgnoreCase) || Has("AMD PyTorch") || Has("Selected AMD ROCm")
                        ? "Retry ROCm in Settings > Optional features > AMD setup."
                        : "Choose Native + extra tracking in First-time setup and install the PC runtime again.";
                return new("A runtime package needs installation or repair", "Python could not import the required package '" + name + "' from Qpro's selected environment.",
                    recovery + " If the import still fails, copy diagnostics from Activity.");
            }
            return new("A Python module could not be imported", "Python could not find '" + name + "'. The complete Activity log identifies the script and environment that requested it.",
                "Extract the entire ready-to-run release ZIP into a new folder and retry Install runtime. Keep your models and captures, and copy diagnostics if it repeats.");
        }
        if (Has("script is missing") || Has("helper is missing") || Has("Missing Qpro script") || Has("Missing bundled"))
            return new("A required app file is missing", "Setup could not find a script or Python module required by this action.", "Extract the entire ready-to-run release ZIP into a new folder, keeping your models and captures, then retry.");
        if (Has("did not detect a supported discrete") || Has("No eligible discrete") || Has("target mismatch") || Has("discrete GPU check failed"))
            return new("The Radeon GPU was not verified", "The GPU check failed; the ROCm environment has not been marked ready.", "Update the AMD driver, confirm the discrete card's model, then retry. Copy diagnostics if it still fails; CPU tracking remains available.");
        if (Has("package/import verification failed before GPU detection") || Has("package dependency verification failed before GPU detection") ||
            Matches(@"No matching distribution found|Could not find a version that satisfies the requirement"))
            return new("The runtime packages could not be verified", "The package download, installation or import stopped before GPU compatibility could be checked.",
                "Check the package, index and download error in Activity, then retry the same setup action. This result does not establish that your GPU is unsupported.");
        if (Matches(@"(?:device|headset|Quest).*(?:offline|not found|unavailable)|no devices/emulators found"))
            return new("The headset connection is unavailable", "ADB could not reach the selected headset. This does not mean its firmware or tracking model is incompatible.",
                "Keep the headset awake. For USB, use Check USB connection in First-time setup; for wireless, connect using the headset's current IP and port. Retry after it shows connected.");
        return new(action + " did not complete",
            "The action stopped before it could confirm success. The original error is in the Activity log below.",
            "Check the red error lines below. Copy diagnostics if you need help before retrying.");
    }
}

// A successful process exit is still unexpected if the user did not press
// Stop. Keep it distinct from an installation failure or normal cleanup.
internal sealed record HubTrackingExitFeedback(string Title, string Detail, string NextStep, bool IsError)
{
    internal const string UserQuitMarker = "QPRO_TRACKING_USER_QUIT source=keyboard";
    internal static bool IsUserQuit(string label, int exitCode, bool outputDrained, string output)
        => label is ("Camera tracking" or "Pupil tracking") && exitCode == 0 && outputDrained
            && output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Any(line => line == UserQuitMarker);
    internal static async Task<HubTrackingExitFeedback?> WaitForStartupAsync(
        Task<HubTrackingExitFeedback?> exitResult, CancellationToken cancellation)
    {
        try { return await exitResult.WaitAsync(TimeSpan.FromSeconds(6), cancellation); }
        catch (TimeoutException)
        {
            return new("Tracking startup could not be verified",
                "The tracking worker exited, but its final diagnostic output did not arrive within six seconds.",
                "Keep the Activity log and review the last worker error before retrying tracking.", true);
        }
    }

    internal static HubTrackingExitFeedback? Complete(string label, int exitCode, bool stopRequested,
        bool outputDrained, string output)
    {
        if (stopRequested) return null;
        if (IsUserQuit(label, exitCode, outputDrained, output))
            return new(label + " stopped by you", "Quit was requested with Q or Escape in the tracking preview or console.",
                "Any other tracking features continue. Press Stop tracking before starting a new session.", false);
        if (exitCode == 0)
            return new(label + " stopped", "The tracking worker exited before Stop tracking was requested.",
                "Review the last Activity lines for the stop reason. Stop any other Qpro features before restarting tracking.", false);
        var failure = HubActionFailure.Explain(label, label + " exited with code " + exitCode + ".", output);
        return new(failure.Title, failure.Detail + (outputDrained ? string.Empty :
            " Some worker output did not finish; the diagnosis may be incomplete."), failure.NextStep, true);
    }
}

internal sealed class HubTrackingStartupException(HubTrackingExitFeedback feedback) : Exception(feedback.Detail)
{
    internal HubTrackingExitFeedback Feedback { get; } = feedback;
}
