using System.Drawing;

namespace QproFaceTracking.Hub;

internal sealed record HubSetupGpuOption(string Id, string Label, string Guidance, bool InstallRocm = false)
{
    internal static readonly HubSetupGpuOption[] Choices =
    [
        new("auto", "Automatic (recommended)", "Checks for NVIDIA CUDA and uses CPU when needed. Choose AMD Radeon below to add experimental ROCm acceleration."),
        new("nvidia", "NVIDIA GeForce / RTX", "Installs NVIDIA CUDA after checking the GPU. GTX 10-series cards use the compatible CUDA runtime. GPU checks still need to pass."),
        new("amd", "AMD Radeon (experimental ROCm)", "Installs the PC runtime, then AMD ROCm for eligible discrete Radeon cards. This can download several gigabytes. Existing verified runtimes remain as fallbacks.", true),
        new("cpu", "CPU only / other GPU", "Installs CPU PyTorch in Qpro's shared PC runtime. Useful when GPU acceleration is unavailable. Existing separate ROCm environments remain available.")
    ];

    internal static HubSetupGpuOption FromId(string? id) => Choices.FirstOrDefault(choice => choice.Id == id) ?? Choices[0];
    internal string[] RuntimeArguments => Id switch
    {
        "nvidia" => ["-Backend", "Cuda"],
        "amd" => ["-SharedRuntime"],
        "cpu" => ["-Backend", "Cpu"],
        _ => []
    };
    public override string ToString() => Label;
}

internal static class HubSetupGpuPreference
{
    internal static HubSetupGpuOption Load(string root)
    {
        var path = Path.Combine(root, "config", "setup-gpu.txt");
        try
        {
            return File.Exists(path) && new FileInfo(path).Length <= 64
                ? HubSetupGpuOption.FromId(File.ReadAllText(path).Trim()) : HubSetupGpuOption.Choices[0];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return HubSetupGpuOption.Choices[0]; }
    }

    internal static void Save(string root, HubSetupGpuOption option)
    {
        var directory = Path.Combine(root, "config");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "setup-gpu.txt");
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, HubSetupGpuOption.FromId(option.Id).Id);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

internal sealed partial class HubForm
{
    private readonly ComboBox _setupGpuType = new HubDropDown() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _setupGpuNote = Info("");
    private bool _setupGpuChoiceLoading;

    private void ConfigureSetupGpuChoice()
    {
        _setupGpuChoiceLoading = true;
        _setupGpuType.AccessibleName = "GPU type for setup";
        _setupGpuType.Items.AddRange(HubSetupGpuOption.Choices);
        _setupGpuType.SelectedItem = _previewOnly ? HubSetupGpuOption.Choices[0] : HubSetupGpuPreference.Load(_root);
        ConfigureDropDown(_setupGpuType);
        _setupGpuChoiceLoading = false;
        _setupGpuType.SelectedIndexChanged += (_, _) =>
        {
            UpdateSetupGpuChoiceNote();
            if (_previewOnly || _setupGpuChoiceLoading) return;
            try { HubSetupGpuPreference.Save(_root, SelectedSetupGpu); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                AppendLog("Could not save the GPU setup choice: " + error.Message);
            }
        };
        UpdateSetupGpuChoiceNote();
    }

    private HubSetupGpuOption SelectedSetupGpu => _setupGpuType.SelectedItem as HubSetupGpuOption ?? HubSetupGpuOption.Choices[0];

    private void UpdateSetupGpuChoiceNote()
    {
        _setupGpuNote.Text = SelectedSetupGpu.Guidance + " Choosing an option does not install anything.";
        _setupRuntimeButton.Text = SelectedSetupGpu.InstallRocm ? "Install runtime + AMD ROCm" : "Install runtime";
        _setupRuntimeButton.AccessibleName = _setupRuntimeButton.Text;
    }

    private Control BuildSetupGpuChoice()
    {
        var panel = new BufferedTableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, Margin = new Padding(0, 4, 0, 10)
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        panel.Controls.Add(FieldLabel("GPU type for setup"), 0, 0);
        panel.Controls.Add(_setupGpuType, 0, 1);
        _setupGpuNote.Tag = "responsive-info";
        _setupGpuNote.Margin = new Padding(0, 6, 0, 0);
        panel.Controls.Add(_setupGpuNote, 0, 2);
        return panel;
    }

    private async Task RunSelectedRuntimeSetupAsync()
    {
        if (!SetupCommandsAvailable || UtilityActionIsBusy()) return;
        var choice = SelectedSetupGpu;
        if (choice.InstallRocm && !_previewOnly)
        {
            await DetectAmdGpuAsync();
            if (IsDisposed || Disposing || _closingInProgress) return;
            if (!AmdInstallEligible)
            {
                var reason = _amdGpuSupported
                    ? HubRocmOsPolicy.BlockedReason(Environment.OSVersion.Version.Build, _experimentalWindows10Rocm.Checked)
                    : "A supported discrete Radeon GPU could not be verified. Integrated graphics cannot use ROCm. Choose Automatic or CPU only, or check AMD compatibility in Settings.";
                SetActionFeedback("AMD setup needs attention", reason ?? "This Windows configuration is not eligible for AMD ROCm setup.", "Review Settings > Optional features > AMD setup before retrying.", true);
                return;
            }
        }
        var ready = await RunSetupStepCoreAsync("PC runtime setup", "setup-runtime.ps1", "PC runtime is ready.",
            "Choose your optional features on Facial tracking, then press Start tracking.", !choice.InstallRocm, choice.RuntimeArguments);
        if (ready && choice.InstallRocm && !IsDisposed && !Disposing && !_closingInProgress)
            await InstallAmdRuntimeAsync(runtimeJustVerified: true, confirm: false);
    }
}
