param([string]$FixtureRoot = (Join-Path $PSScriptRoot 'artifacts\runtime-update-fixtures'))

$ErrorActionPreference = 'Stop'
$fixture = Join-Path ([IO.Path]::GetFullPath($FixtureRoot)) ('update-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture -Force | Out-Null
$checks = 0
function Assert-Equal($Expected, $Actual, [string]$Context) {
    if ($Expected -ne $Actual) { throw "$Context expected '$Expected', found '$Actual'" }
    $script:checks++
}
function Assert-True([bool]$Actual, [string]$Context) { Assert-Equal $true $Actual $Context }

# This executable models just the subprocess boundary. It never imports Python,
# downloads a wheel or writes outside each private synthetic test environment.
$fakeSource = @'
using System;
using System.IO;
using System.Linq;
public static class RuntimeFixturePython {
    public static int Main(string[] args) {
        string fixture = Environment.GetEnvironmentVariable("QPRO_RUNTIME_TEST_FIXTURE");
        if (String.IsNullOrEmpty(fixture)) return 99;
        string executable = System.Reflection.Assembly.GetExecutingAssembly().Location;
        string joined = String.Join(" ", args);
        foreach (string name in new[] { "CUDA_VISIBLE_DEVICES", "HIP_VISIBLE_DEVICES", "ROCR_VISIBLE_DEVICES", "GPU_DEVICE_ORDINAL" }) {
            if (Environment.GetEnvironmentVariable(name) != null) return 93;
        }
        if (Path.GetFileName(executable).Equals("nvidia-smi.exe", StringComparison.OrdinalIgnoreCase)) {
            File.AppendAllText(Path.Combine(fixture, "nvidia-calls.txt"), "query" + Environment.NewLine);
            if (File.Exists(Path.Combine(fixture, "nvidia"))) { string name = File.ReadAllText(Path.Combine(fixture, "nvidia")).Trim(); Console.WriteLine(name == "yes" ? "Fixture NVIDIA GPU" : name); return 0; }
            return 1;
        }
        File.AppendAllText(Path.Combine(fixture, "calls.txt"), executable + "\t" + joined + Environment.NewLine);
        if (args.Contains("-m") && args.Contains("venv")) {
            string destination = args[args.Length - 1];
            Directory.CreateDirectory(Path.Combine(destination, "Scripts"));
            File.Copy(executable, Path.Combine(destination, "Scripts", "python.exe"));
            File.WriteAllText(Path.Combine(destination, "backend.txt"), "cpu");
            return 0;
        }
        string venv = Path.GetDirectoryName(Path.GetDirectoryName(executable));
        string backendFile = Path.Combine(venv, "backend.txt");
        string backend = File.Exists(backendFile) ? File.ReadAllText(backendFile).Trim() : "cpu";
        bool mutated = File.Exists(Path.Combine(venv, "pip-mutated.txt"));
        if (joined.Contains("-m pip")) {
            if (!args.Contains("-I") || !args.Contains("--isolated") || !args.Contains("--no-user")) return 91;
            if (Environment.GetEnvironmentVariable("PIP_CONFIG_FILE") != "nul" ||
                Environment.GetEnvironmentVariable("PIP_TARGET") != null ||
                Environment.GetEnvironmentVariable("PIP_PREFIX") != null ||
                Environment.GetEnvironmentVariable("PYTHONPATH") != null ||
                Environment.GetEnvironmentVariable("PYTHONHOME") != null) return 92;
            File.WriteAllText(Path.Combine(venv, "pip-mutated.txt"), joined);
            if (args.Contains("-r") && File.Exists(Path.Combine(fixture, "fail-requirements"))) { Console.Error.WriteLine("Synthetic requirements failure"); return 23; }
            if (joined.Contains("/cu128") || joined.Contains("/cu126")) {
                if (File.Exists(Path.Combine(fixture, "fail-cuda-download"))) return 24;
                File.WriteAllText(backendFile, "cuda");
            }
            if (joined.Contains("/cpu")) {
                if (File.Exists(Path.Combine(fixture, "fail-cpu-download"))) return 28;
                if (!File.Exists(Path.Combine(fixture, "keep-gpu-wheel"))) File.WriteAllText(backendFile, "cpu");
            }
            Console.WriteLine("Synthetic pip completed"); return 0;
        }
        if (joined.Contains("get_device_name(0)")) {
            if (File.Exists(Path.Combine(fixture, "torch-gpu-name"))) {
                if (File.Exists(Path.Combine(fixture, "torch-gpu-warning"))) Console.Error.WriteLine("UserWarning: NVIDIA GeForce GTX 1080 sm_61 is not compatible with this PyTorch installation.");
                string capPath = Path.Combine(fixture, "torch-gpu-capability");
                string cap = File.Exists(capPath) ? File.ReadAllText(capPath).Trim() : "6.1";
                Console.WriteLine("QPRO_CUDA_DEVICE_V1|" + cap + "|" + File.ReadAllText(Path.Combine(fixture, "torch-gpu-name")).Trim()); return 0;
            }
            if (File.Exists(Path.Combine(fixture, "torch-gpu-warning"))) { Console.Error.WriteLine("UserWarning: CUDA compatibility warning without a device record"); return 0; }
            return 1;
        }
        if (joined.Contains("device='cuda'") && !mutated && File.Exists(Path.Combine(fixture, "old-gpu-incompatible"))) return 27;
        if (joined.Contains("sys.prefix != sys.base_prefix")) return File.Exists(Path.Combine(fixture, "wrong-prefix")) ? 9 : 0;
        if (joined.Contains("import cv2,numpy,torch") && joined.Contains("torch.arange") && mutated && File.Exists(Path.Combine(fixture, "fail-final"))) return 25;
        if (joined.Contains("torch.version.cuda is None")) return backend == "cpu" ? 0 : 1;
        if (joined.Contains("torch.version.cuda") && backend != "cuda") return 1;
        if (joined.Contains("device='cuda'") && mutated && File.Exists(Path.Combine(fixture, "fail-gpu"))) return 26;
        Console.WriteLine("Synthetic Python check completed"); return 0;
    }
}
'@
$fakeExe = Join-Path $fixture 'fixture-python.exe'
Add-Type -TypeDefinition $fakeSource -Language CSharp -OutputAssembly $fakeExe -OutputType ConsoleApplication
$setupSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'setup-runtime.ps1'))
$recipe = 'a' * 64
$oldRecipe = 'b' * 64
$powershell = Join-Path $PSHOME 'powershell.exe'
$savedEnvironment = @{}
$isolatedVariables = @('PIP_TARGET', 'PIP_PREFIX', 'PIP_CONFIG_FILE', 'PYTHONPATH', 'PYTHONHOME', 'CUDA_VISIBLE_DEVICES', 'HIP_VISIBLE_DEVICES', 'ROCR_VISIBLE_DEVICES', 'GPU_DEVICE_ORDINAL')
foreach ($name in (@('LOCALAPPDATA', 'PATH', 'QPRO_PYTHON', 'QPRO_RUNTIME_TEST_FIXTURE') + $isolatedVariables)) {
    $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}

function New-Scenario([string]$Name, [string]$Backend = 'cpu', [string]$ReceiptRecipe = $oldRecipe, [switch]$NoSharedRuntime) {
    $case = Join-Path $fixture $Name
    $source = Join-Path $case 'QproRuntime'
    $local = Join-Path $case 'LocalAppData'
    $shared = Join-Path $local 'QproFaceTracking\runtime'
    $venv = Join-Path $shared '.venv'
    New-Item -ItemType Directory -Path $source, (Join-Path $case 'bin'), (Join-Path $case 'foreign-python') -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $source 'setup-runtime.ps1'), $setupSource)
    [IO.File]::Copy((Join-Path $PSScriptRoot 'runtime-recovery.ps1'), (Join-Path $source 'runtime-recovery.ps1'))
    [IO.File]::WriteAllText((Join-Path $source 'requirements-runtime.txt'), 'synthetic-dependency==1.0')
    [IO.File]::WriteAllText((Join-Path $source 'runtime-python.ps1'), 'function Test-QproPython312([string]$Python) { return (Test-Path -LiteralPath $Python -PathType Leaf) }')
    [IO.File]::WriteAllText((Join-Path $source 'release-manifest.json'), ('{"componentUpdates":{"schema":1,"runtimeRecipe":"' + $recipe + '"}}'))
    [IO.File]::Copy($fakeExe, (Join-Path $case 'bin\nvidia-smi.exe'))
    [IO.File]::Copy($fakeExe, (Join-Path $case 'foreign-python\python.exe'))
    $record = @{ format = 'qpro-runtime-ready-v1'; python = (Join-Path $venv 'Scripts\python.exe'); recipeSha256 = $ReceiptRecipe; completedUtc = '2020-01-01T00:00:00Z' } | ConvertTo-Json
    if ($NoSharedRuntime) {
        # Seed only a synthetic private base interpreter. Production setup must
        # create the missing venv and install its dependencies through the fake.
        $privateBase = Join-Path $shared 'python-3.12.10'
        New-Item -ItemType Directory -Path $privateBase -Force | Out-Null
        [IO.File]::Copy($fakeExe, (Join-Path $privateBase 'python.exe'))
    } else {
        New-Item -ItemType Directory -Path (Join-Path $venv 'Scripts') -Force | Out-Null
        [IO.File]::Copy($fakeExe, (Join-Path $venv 'Scripts\python.exe'))
        [IO.File]::WriteAllText((Join-Path $venv 'backend.txt'), $Backend)
        [IO.File]::WriteAllText((Join-Path $venv 'original.txt'), 'Original environment content')
        [IO.File]::WriteAllText((Join-Path $shared 'runtime-ready.json'), $record)
    }
    return [pscustomobject]@{ Root = $case; Source = $source; Local = $local; Shared = $shared; Venv = $venv; OriginalReceipt = $record }
}

function Run-Scenario($Scenario, [switch]$Update, [switch]$Repair, [switch]$Custom, [switch]$Polluted, [switch]$ObserveRestoration, [string]$Backend = '', [switch]$SharedRuntime) {
    $env:LOCALAPPDATA = $Scenario.Local
    $env:PATH = (Join-Path $Scenario.Root 'bin') + ';' + $savedEnvironment.PATH
    $env:QPRO_RUNTIME_TEST_FIXTURE = $Scenario.Root
    $env:QPRO_PYTHON = if ($Custom) { Join-Path $Scenario.Root 'foreign-python\python.exe' } else { $null }
    foreach ($key in $isolatedVariables) {
        [Environment]::SetEnvironmentVariable($key, $(if ($Polluted) { Join-Path $Scenario.Root ('foreign-' + $key) } else { $null }), 'Process')
    }
    $arguments = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $Scenario.Source 'setup-runtime.ps1'))
    if ($ObserveRestoration) {
        $runner = Join-Path $Scenario.Root 'observe-environment.ps1'
        $runnerSource = @'
param([string]$SetupPath, [switch]$Update, [string]$Backend = 'Auto', [switch]$SharedRuntime)
$code = 0
try { & $SetupPath -Update:$Update -Backend $Backend -SharedRuntime:$SharedRuntime }
catch { Write-Host $_.Exception.Message; $code = 1 }
finally {
    $snapshot = @{}
    foreach ($name in @('PIP_TARGET', 'PIP_PREFIX', 'PIP_CONFIG_FILE', 'PYTHONPATH', 'PYTHONHOME', 'CUDA_VISIBLE_DEVICES', 'HIP_VISIBLE_DEVICES', 'ROCR_VISIBLE_DEVICES', 'GPU_DEVICE_ORDINAL')) {
        $snapshot[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    }
    [IO.File]::WriteAllText((Join-Path $env:QPRO_RUNTIME_TEST_FIXTURE 'restored-environment.json'), ($snapshot | ConvertTo-Json))
}
exit $code
'@
        [IO.File]::WriteAllText($runner, $runnerSource)
        $arguments = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $runner, '-SetupPath', (Join-Path $Scenario.Source 'setup-runtime.ps1'))
    }
    if ($Update) { $arguments += '-Update' }
    if ($Repair) { $arguments += '-Repair' }
    if ($Backend) { $arguments += @('-Backend', $Backend) }
    if ($SharedRuntime) { $arguments += '-SharedRuntime' }
    $previous = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        $output = @(& $powershell @arguments 2>&1 | ForEach-Object { $_.ToString() })
        $code = $LASTEXITCODE
    } finally { $ErrorActionPreference = $previous }
    [IO.File]::WriteAllLines((Join-Path $Scenario.Root 'output.txt'), [string[]]$output)
    return [pscustomobject]@{ ExitCode = $code; Text = ($output -join "`n"); Calls = $(if (Test-Path -LiteralPath (Join-Path $Scenario.Root 'calls.txt')) { [IO.File]::ReadAllText((Join-Path $Scenario.Root 'calls.txt')) } else { '' }) }
}

function Read-Receipt($Scenario) { return ([IO.File]::ReadAllText((Join-Path $Scenario.Shared 'runtime-ready.json')) | ConvertFrom-Json) }
function Assert-Restored($Scenario, [string]$Context) {
    Assert-Equal $Scenario.OriginalReceipt ([IO.File]::ReadAllText((Join-Path $Scenario.Shared 'runtime-ready.json'))) "$Context original receipt"
    Assert-Equal 'Original environment content' ([IO.File]::ReadAllText((Join-Path $Scenario.Venv 'original.txt'))) "$Context original file"
    Assert-Equal $false (Test-Path -LiteralPath (Join-Path $Scenario.Venv 'pip-mutated.txt')) "$Context pip changes removed"
    Assert-Equal (Get-FileHash -LiteralPath $fakeExe).Hash (Get-FileHash -LiteralPath (Join-Path $Scenario.Venv 'Scripts\python.exe')).Hash "$Context interpreter preserved"
}

try {
    $case = New-Scenario 'old-cpu-recipe'
    $result = Run-Scenario $case -Update -Custom -Polluted -ObserveRestoration
    Assert-Equal 0 $result.ExitCode 'Update succeeds under inherited external pip/Python settings'
    Assert-True ($result.Calls -match '--upgrade -r') 'Requirements upgraded'
    Assert-True ($result.Calls -match '--index-url https://download.pytorch.org/whl/cpu') 'CPU backend chosen'
    Assert-Equal $false ($result.Calls.Contains('foreign-python')) 'Custom Python never invoked by updater'
    Assert-Equal $recipe (Read-Receipt $case).recipeSha256 'New recipe certified after install'
    Assert-Equal 'cpu' (Read-Receipt $case).backend 'CPU validation recorded'
    Assert-Equal 0 @(Get-ChildItem -LiteralPath $case.Shared -Directory -Filter 'runtime-backup-*').Count 'Recovery copy removed after success'
    $restored = [IO.File]::ReadAllText((Join-Path $case.Root 'restored-environment.json')) | ConvertFrom-Json
    foreach ($key in $isolatedVariables) {
        Assert-Equal $false (Test-Path -LiteralPath (Join-Path $case.Root ('foreign-' + $key))) "Foreign $key target untouched"
        Assert-Equal (Join-Path $case.Root ('foreign-' + $key)) $restored.$key "Successful setup restores inherited $key"
    }

    $case = New-Scenario 'same-recipe-fast-path' 'cpu' $recipe
    $result = Run-Scenario $case
    Assert-Equal 0 $result.ExitCode 'Current healthy recipe reused'
    Assert-Equal $false ($result.Calls.Contains('-m pip')) 'Current healthy recipe does not reinstall'
    Assert-Equal $case.OriginalReceipt ([IO.File]::ReadAllText((Join-Path $case.Shared 'runtime-ready.json'))) 'Healthy fast path does not rewrite receipt'

    foreach ($oldBackend in @('cuda', 'rocm')) {
        $case = New-Scenario ('explicit-cpu-replaces-' + $oldBackend) $oldBackend $recipe
        [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), 'NVIDIA GeForce GTX 1080')
        $result = Run-Scenario $case -Backend Cpu -Custom -Polluted -ObserveRestoration
        Assert-Equal 0 $result.ExitCode "CPU choice replaces $oldBackend with current receipt"
        Assert-True ($result.Calls -match '--upgrade --force-reinstall torch>=2.7,<3 --index-url https://download.pytorch.org/whl/cpu') "CPU choice forces replacement of $oldBackend wheel"
        Assert-Equal $false ($result.Calls.Contains('/cu12')) "CPU choice never installs CUDA over $oldBackend"
        Assert-Equal $false ($result.Calls.Contains("device='cuda'")) "CPU choice skips GPU arithmetic for $oldBackend"
        Assert-Equal $false ($result.Calls.Contains('get_device_name(0)')) "CPU choice skips GPU metadata for $oldBackend"
        Assert-Equal $false (Test-Path -LiteralPath (Join-Path $case.Root 'nvidia-calls.txt')) "CPU choice skips NVIDIA driver detection for $oldBackend"
        Assert-Equal $false ($result.Calls.Contains('foreign-python')) "CPU choice leaves custom Python independent for $oldBackend"
        Assert-Equal 'cpu' (Read-Receipt $case).backend "CPU choice records verified CPU for $oldBackend"
        $restored = [IO.File]::ReadAllText((Join-Path $case.Root 'restored-environment.json')) | ConvertFrom-Json
        foreach ($key in $isolatedVariables) {
            Assert-Equal (Join-Path $case.Root ('foreign-' + $key)) $restored.$key "Explicit CPU restores inherited $key"
        }
    }

    $case = New-Scenario 'explicit-cpu-current-reused' 'cpu' $recipe
    [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), 'yes')
    $result = Run-Scenario $case -Backend Cpu
    Assert-Equal 0 $result.ExitCode 'CPU choice reuses verified current CPU runtime'
    Assert-Equal $false ($result.Calls.Contains('-m pip')) 'CPU fast path avoids reinstall'
    Assert-Equal $false (Test-Path -LiteralPath (Join-Path $case.Root 'nvidia-calls.txt')) 'CPU fast path skips NVIDIA query'

    foreach ($failure in @('fail-cpu-download', 'keep-gpu-wheel')) {
        $case = New-Scenario ('explicit-cpu-' + $failure) 'cuda' $recipe
        [IO.File]::WriteAllText((Join-Path $case.Root $failure), 'yes')
        $result = Run-Scenario $case -Backend Cpu
        Assert-True ($result.ExitCode -ne 0) "CPU choice reports $failure"
        Assert-Restored $case "CPU choice $failure"
    }

    foreach ($oldBackend in @('cpu', 'cuda')) {
        $case = New-Scenario ('explicit-cuda-no-nvidia-' + $oldBackend) $oldBackend $recipe
        [IO.File]::WriteAllText((Join-Path $case.Root 'old-gpu-incompatible'), 'yes')
        $result = Run-Scenario $case -Backend Cuda -Custom
        Assert-True ($result.ExitCode -ne 0) "CUDA choice refuses unvalidated $oldBackend without NVIDIA detection"
        Assert-True ($result.Text.Contains('No packages were changed')) 'Missing NVIDIA has actionable non-mutation result'
        Assert-Equal $false ($result.Calls.Contains('-m pip')) 'Missing NVIDIA cannot modify runtime packages'
        Assert-Equal $false ($result.Calls.Contains('foreign-python')) 'CUDA choice does not probe custom Python'
        Assert-Equal 0 @(Get-ChildItem -LiteralPath $case.Shared -Directory -Filter 'runtime-backup-*').Count 'Missing NVIDIA refused before recovery copy'
        Assert-Restored $case 'Missing NVIDIA explicit choice'
    }

    $case = New-Scenario 'explicit-cuda-working-without-detection' 'cuda' $recipe
    $result = Run-Scenario $case -Backend Cuda
    Assert-Equal 0 $result.ExitCode 'CUDA choice can reuse actual verified CUDA without nvidia-smi detection'
    Assert-True ($result.Calls.Contains('torch.nn.functional.conv2d')) 'CUDA choice requires actual GPU convolution before ready fast path'
    Assert-Equal $false ($result.Calls.Contains('-m pip')) 'Verified existing CUDA avoids reinstall'

    foreach ($failure in @('', 'fail-gpu', 'fail-cuda-download')) {
        $case = New-Scenario ('explicit-cuda-pascal-' + $(if ($failure) { $failure } else { 'success' })) 'cpu' $recipe
        [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), 'NVIDIA GeForce GTX 1080')
        if ($failure) { [IO.File]::WriteAllText((Join-Path $case.Root $failure), 'yes') }
        $result = Run-Scenario $case -Backend Cuda
        Assert-Equal 0 $result.ExitCode 'CUDA choice completes with verified GPU or CPU fallback'
        Assert-True ($result.Calls.Contains('torch==2.14.1+cu126 --index-url https://download.pytorch.org/whl/cu126')) 'Explicit CUDA preserves GTX 10 compatible wheel selection'
        Assert-True ($result.Calls.Contains('torch.nn.functional.conv2d')) 'Explicit CUDA exercises GPU convolution'
        Assert-Equal $(if ($failure) { 'cpu' } else { 'cuda' }) (Read-Receipt $case).backend 'Explicit CUDA receipt reflects actual verified backend'
        if ($failure) { Assert-True ($result.Text.Contains('CPU fallback passed verification. NVIDIA GPU acceleration is not ready')) 'CUDA failure explains verified CPU fallback without GPU success claim' }
    }

    $case = New-Scenario 'explicit-cuda-working-gpu-update-rollback' 'cuda' $recipe
    [IO.File]::WriteAllText((Join-Path $case.Root 'fail-gpu'), 'yes')
    $result = Run-Scenario $case -Backend Cuda -Update
    Assert-True ($result.ExitCode -ne 0) 'Explicit CUDA preserves previous working GPU when update fails GPU checks'
    Assert-Restored $case 'Explicit CUDA failed GPU update'

    $case = New-Scenario 'explicit-auto-custom-runtime' 'cpu' $recipe
    $result = Run-Scenario $case -Backend Auto -Custom
    Assert-Equal 0 $result.ExitCode 'Explicit Auto preserves custom runtime handling'
    Assert-True ($result.Calls.Contains('foreign-python')) 'Auto still checks independently configured Python'
    Assert-Equal $false ($result.Calls.Contains('-m pip')) 'Auto custom-ready path does not install'

    $case = New-Scenario 'amd-base-with-custom-python-and-no-shared-runtime' -NoSharedRuntime
    $customHash = (Get-FileHash -LiteralPath (Join-Path $case.Root 'foreign-python\python.exe')).Hash
    [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), 'NVIDIA GeForce GTX 1080')
    Assert-Equal $false (Test-Path -LiteralPath $case.Venv) 'AMD base fixture starts without a shared virtual environment'
    $result = Run-Scenario $case -Backend Auto -SharedRuntime -Custom -Polluted -ObserveRestoration
    Assert-Equal 0 $result.ExitCode 'AMD shared base setup succeeds with custom Python and no shared runtime'
    Assert-True ($result.Calls.Contains('-m venv')) 'Shared-only Auto setup provisions the missing private virtual environment'
    Assert-True ($result.Calls.Contains('-m pip')) 'Shared-only Auto setup installs tracking requirements'
    Assert-True ($result.Calls.Contains('torch==2.14.1+cu126 --index-url https://download.pytorch.org/whl/cu126')) 'AMD shared base retains automatic NVIDIA fallback selection'
    Assert-Equal $false ($result.Calls.Contains('foreign-python')) 'Shared-only Auto never invokes custom Python'
    Assert-Equal $customHash (Get-FileHash -LiteralPath (Join-Path $case.Root 'foreign-python\python.exe')).Hash 'Shared-only Auto preserves custom interpreter bytes'
    Assert-Equal $recipe (Read-Receipt $case).recipeSha256 'Shared-only Auto certifies installed release recipe'
    Assert-Equal 'cuda' (Read-Receipt $case).backend 'Shared-only Auto certifies GPU checks for NVIDIA fallback'
    $restored = [IO.File]::ReadAllText((Join-Path $case.Root 'restored-environment.json')) | ConvertFrom-Json
    foreach ($key in $isolatedVariables) {
        Assert-Equal (Join-Path $case.Root ('foreign-' + $key)) $restored.$key "Shared-only Auto restores inherited $key"
    }

    $case = New-Scenario 'invalid-backend-rejected' 'cpu' $recipe
    $result = Run-Scenario $case -Backend Unsupported
    Assert-True ($result.ExitCode -ne 0) 'Unsupported backend is rejected by parameter validation'
    Assert-Equal '' $result.Calls 'Unsupported backend cannot invoke dependencies'
    Assert-Restored $case 'Invalid backend'

    $case = New-Scenario 'old-recipe-manual-setup'
    $result = Run-Scenario $case
    Assert-Equal 0 $result.ExitCode 'Manual setup upgrades old receipt once'
    Assert-True ($result.Calls.Contains('-m pip')) 'Old receipt is not certified by imports alone'
    Assert-Equal $recipe (Read-Receipt $case).recipeSha256 'Manual setup records installed recipe'

    $case = New-Scenario 'forced-current-update' 'cpu' $recipe
    $result = Run-Scenario $case -Update
    Assert-Equal 0 $result.ExitCode 'Explicit update bypasses healthy recipe'
    Assert-True ($result.Calls.Contains('-m pip')) 'Explicit update installs requirements'

    $case = New-Scenario 'repair-current-runtime' 'cpu' $recipe
    $interrupted = Join-Path $case.Shared ('runtime-restore-' + [Guid]::NewGuid().ToString('N') + '.json')
    [IO.File]::WriteAllText($interrupted, '{"format":"qpro-runtime-restore-v1","phase":"previous-saved"}')
    $result = Run-Scenario $case -Repair -Custom
    Assert-Equal 0 $result.ExitCode 'Repair succeeds for the current healthy recipe'
    Assert-True ($result.Calls -match '--upgrade --force-reinstall -r') 'Repair reinstalls runtime libraries'
    Assert-True ($result.Calls -match '--upgrade --force-reinstall torch>=2.7,<3') 'Repair reinstalls PyTorch'
    Assert-Equal $false ($result.Calls.Contains('foreign-python')) 'Repair never mutates explicit external Python'
    Assert-Equal 'recovered' (([IO.File]::ReadAllText($interrupted) | ConvertFrom-Json).phase) 'Checked repair resolves interrupted recovery records'

    $case = New-Scenario 'cuda-preserved-without-driver-detection' 'cuda'
    $result = Run-Scenario $case -Update
    Assert-Equal 0 $result.ExitCode 'Working CUDA preserved when driver query misses it'
    Assert-True ($result.Calls.Contains('/cu128')) 'CUDA wheel selected'
    Assert-Equal $false ($result.Calls.Contains('/whl/cpu')) 'Existing CUDA not downgraded'
    Assert-Equal 'cuda' (Read-Receipt $case).backend 'GPU tensor validation recorded'

    $case = New-Scenario 'incompatible-cuda-without-driver-detection' 'cuda' $recipe
    [IO.File]::WriteAllText((Join-Path $case.Root 'old-gpu-incompatible'), 'yes')
    [IO.File]::WriteAllText((Join-Path $case.Root 'torch-gpu-name'), 'NVIDIA GeForce GTX 1080')
    $result = Run-Scenario $case
    Assert-Equal 0 $result.ExitCode 'Manual setup repairs incompatible CUDA when driver query misses it'
    Assert-True ($result.Calls.Contains('-m pip')) 'Failed existing CUDA check cannot take the healthy fast path'
    Assert-True ($result.Calls.Contains('/cu126')) 'Torch device metadata selects the compatible wheel without nvidia-smi'
    Assert-Equal 'cuda' (Read-Receipt $case).backend 'Repaired CUDA passes tensor and convolution checks'

    $case = New-Scenario 'cpu-replaced-on-nvidia'
    [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), 'yes')
    $result = Run-Scenario $case -Update
    Assert-Equal 0 $result.ExitCode 'NVIDIA upgrade succeeds'
    Assert-True ($result.Calls -match '--force-reinstall torch>=2.7,<3 --index-url https://download.pytorch.org/whl/cu128') 'CPU wheel forced to CUDA'

    $pascalIndex = 0
    foreach ($gpuName in @('NVIDIA GeForce GTX 750 Ti', 'NVIDIA GeForce GTX 980 Ti', 'NVIDIA GeForce GTX 1050Ti', 'NVIDIA GeForce GTX 1050 Ti', 'NVIDIA GeForce GTX 1060', 'NVIDIA GeForce GTX 1070', 'NVIDIA GeForce GTX 1080 Ti', 'NVIDIA GeForce GTX 1080 (Notebook)')) {
        $pascalIndex++
        $case = New-Scenario ('pascal-' + $pascalIndex + '-' + ($gpuName -replace '[^0-9A-Za-z]', '')) 'cuda' $recipe
        [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), $gpuName)
        [IO.File]::WriteAllText((Join-Path $case.Root 'old-gpu-incompatible'), 'fail')
        $result = Run-Scenario $case
        Assert-Equal 0 $result.ExitCode "$gpuName incompatible existing CUDA repaired"
        Assert-True ($result.Calls.Contains('torch==2.14.1+cu126 --index-url https://download.pytorch.org/whl/cu126')) "$gpuName pinned Pascal wheel chosen"
        Assert-Equal $false ($result.Calls.Contains('/cu128')) "$gpuName modern wheel not installed"
        Assert-True ($result.Calls.Contains('torch.nn.functional.conv2d')) "$gpuName convolution kernel checked"
        Assert-Equal 'cuda' (Read-Receipt $case).backend "$gpuName verified GPU recorded"
    }

    foreach ($gpuName in @('NVIDIA GeForce GTX 1660 Ti', 'NVIDIA GeForce RTX 3060', 'NVIDIA GeForce RTX 5090')) {
        $case = New-Scenario ('modern-' + ($gpuName -replace '[^0-9A-Za-z]', ''))
        [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), $gpuName)
        $result = Run-Scenario $case -Update
        Assert-Equal 0 $result.ExitCode "$gpuName setup succeeds"
        Assert-True ($result.Calls.Contains('/cu128')) "$gpuName keeps modern wheel route"
        Assert-Equal $false ($result.Calls.Contains('/cu126')) "$gpuName does not use Pascal wheel"
    }

    $case = New-Scenario 'mixed-adapters-runtime-device-zero' 'cuda'
    [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), "NVIDIA GeForce RTX 5090`nNVIDIA GeForce GTX 1080")
    [IO.File]::WriteAllText((Join-Path $case.Root 'torch-gpu-name'), 'NVIDIA GeForce GTX 1080')
    $result = Run-Scenario $case -Update
    Assert-Equal 0 $result.ExitCode 'Mixed adapters follow actual Torch device zero'
    Assert-True ($result.Calls.Contains('/cu126')) 'Actual Pascal device zero gets compatible wheel'

    $case = New-Scenario 'pascal-warning-before-tagged-name' 'cuda' $recipe
    [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), 'NVIDIA GeForce GTX 1080')
    [IO.File]::WriteAllText((Join-Path $case.Root 'torch-gpu-name'), 'NVIDIA GeForce GTX 1080')
    [IO.File]::WriteAllText((Join-Path $case.Root 'torch-gpu-warning'), 'warn')
    [IO.File]::WriteAllText((Join-Path $case.Root 'old-gpu-incompatible'), 'fail')
    $result = Run-Scenario $case
    Assert-Equal 0 $result.ExitCode 'Compatibility warning does not hide tagged Pascal device'
    Assert-True ($result.Calls.Contains('/cu126')) 'Warning before Pascal name keeps compatible wheel'
    Assert-Equal $false ($result.Calls.Contains('/cu128')) 'Warning is not treated as a modern GPU name'

    $case = New-Scenario 'warning-without-device-record' 'cuda'
    [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), 'NVIDIA GeForce GTX 1080')
    [IO.File]::WriteAllText((Join-Path $case.Root 'torch-gpu-warning'), 'warn')
    $result = Run-Scenario $case -Update
    Assert-Equal 0 $result.ExitCode 'Missing tagged device does not erase nvidia-smi result'
    Assert-True ($result.Calls.Contains('/cu126')) 'Untagged diagnostic preserves Pascal selection'

    $case = New-Scenario 'legacy-device-capability' 'cuda'
    [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), 'NVIDIA Quadro M5000')
    [IO.File]::WriteAllText((Join-Path $case.Root 'torch-gpu-name'), 'NVIDIA Quadro M5000')
    [IO.File]::WriteAllText((Join-Path $case.Root 'torch-gpu-capability'), '5.2')
    $result = Run-Scenario $case -Update
    Assert-Equal 0 $result.ExitCode 'Maxwell capability detected through Torch'
    Assert-True ($result.Calls.Contains('/cu126')) 'Legacy capability gets compatible wheel independent of model name'

    $case = New-Scenario 'new-cuda-kernel-failure-cpu-fallback'
    [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), 'NVIDIA GeForce GTX 1080')
    [IO.File]::WriteAllText((Join-Path $case.Root 'fail-gpu'), 'fail')
    $result = Run-Scenario $case -Update
    Assert-Equal 0 $result.ExitCode 'Unusable new CUDA runtime receives verified CPU fallback'
    Assert-True ($result.Calls.Contains('/cu126')) 'Compatible CUDA attempted first'
    Assert-True ($result.Calls.Contains('/whl/cpu')) 'CPU build installed after CUDA kernel failure'
    Assert-Equal 'cpu' (Read-Receipt $case).backend 'CPU fallback accurately recorded'

    foreach ($failure in @('fail-requirements', 'fail-final', 'fail-cuda-download', 'fail-gpu')) {
        $backend = if ($failure -in @('fail-cuda-download', 'fail-gpu')) { 'cuda' } else { 'cpu' }
        $case = New-Scenario $failure $backend
        [IO.File]::WriteAllText((Join-Path $case.Root $failure), 'fail')
        $result = Run-Scenario $case -Update
        Assert-True ($result.ExitCode -ne 0) "$failure reported"
        Assert-Restored $case $failure
        Assert-True ($result.Text.Contains('previous Qpro PC runtime and its ready record were restored')) "$failure restore reported"
    }

    $case = New-Scenario 'gpu-masks-restored-on-failure' 'cuda'
    [IO.File]::WriteAllText((Join-Path $case.Root 'nvidia'), 'yes')
    [IO.File]::WriteAllText((Join-Path $case.Root 'fail-requirements'), 'fail')
    $result = Run-Scenario $case -Update -Polluted -ObserveRestoration
    Assert-True ($result.ExitCode -ne 0) 'Polluted setup failure returned'
    Assert-True ($result.Calls.Contains('-m pip')) 'Inherited GPU masks did not block private checks'
    Assert-Restored $case 'Polluted setup failure'
    $restored = [IO.File]::ReadAllText((Join-Path $case.Root 'restored-environment.json')) | ConvertFrom-Json
    foreach ($key in $isolatedVariables) {
        Assert-Equal (Join-Path $case.Root ('foreign-' + $key)) $restored.$key "Failed setup restores inherited $key"
    }

    $case = New-Scenario 'recovery-copy-failed'
    $copyLine = '[IO.File]::Copy($file.FullName, (Join-Path $savedEnvironment $file.FullName.Substring($venvRoot.Length + 1)), $false)'
    Assert-True ($setupSource.Contains($copyLine)) 'Recovery copy fault point exists'
    $faultedSource = $setupSource.Replace($copyLine, ($copyLine + '; throw "Synthetic disk copy failure"'))
    [IO.File]::WriteAllText((Join-Path $case.Source 'setup-runtime.ps1'), $faultedSource)
    $result = Run-Scenario $case -Update
    Assert-True ($result.ExitCode -ne 0) 'Recovery copy failure returned'
    Assert-Equal $false ($result.Calls.Contains('-m pip')) 'Incomplete backup cannot start install'
    Assert-Restored $case 'Recovery copy failure'

    $case = New-Scenario 'partial-runtime-bootstrap-failed'
    Remove-Item -LiteralPath (Join-Path $case.Venv 'Scripts\python.exe')
    $result = Run-Scenario $case -Update
    Assert-True ($result.ExitCode -ne 0) 'Missing-interpreter repair reports absent bundled archive'
    Assert-True ($result.Text.Contains('bundled private Python archive is missing')) 'Partial runtime repair retains original bootstrap error'
    Assert-Equal $false ($result.Text.Contains('Recovery also failed')) 'Partial runtime is a valid completed recovery copy'
    Assert-Equal $case.OriginalReceipt ([IO.File]::ReadAllText((Join-Path $case.Shared 'runtime-ready.json'))) 'Partial runtime original receipt restored'
    Assert-Equal 'Original environment content' ([IO.File]::ReadAllText((Join-Path $case.Venv 'original.txt'))) 'Partial runtime original content restored'
    Assert-Equal $false (Test-Path -LiteralPath (Join-Path $case.Venv 'Scripts\python.exe')) 'Partial runtime missing interpreter preserved exactly'
    Assert-Equal 2 @(Get-ChildItem -LiteralPath $case.Venv -File -Force -Recurse).Count 'Partial runtime original file inventory restored'

    $case = New-Scenario 'ready-receipt-write-failed'
    $tokens = $null; $parseErrors = $null
    $ast = [Management.Automation.Language.Parser]::ParseInput($setupSource, [ref]$tokens, [ref]$parseErrors)
    $writeReady = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Write-ReadyMarker' }, $true)
    $faultedSource = $setupSource.Remove($writeReady.Extent.StartOffset, $writeReady.Extent.EndOffset - $writeReady.Extent.StartOffset).Insert($writeReady.Extent.StartOffset, 'function Write-ReadyMarker([string]$Python, [string]$Recipe, [string]$Backend) { throw "Synthetic receipt disk failure" }')
    [IO.File]::WriteAllText((Join-Path $case.Source 'setup-runtime.ps1'), $faultedSource)
    $result = Run-Scenario $case -Update
    Assert-True ($result.ExitCode -ne 0) 'Failed certification returns failure'
    Assert-Restored $case 'Failed certification'

    $case = New-Scenario 'concurrent-setup-refused'
    $hasher = [Security.Cryptography.SHA256]::Create()
    try { $runtimeKey = [BitConverter]::ToString($hasher.ComputeHash([Text.Encoding]::UTF8.GetBytes([IO.Path]::GetFullPath($case.Shared).ToLowerInvariant()))).Replace('-', '') }
    finally { $hasher.Dispose() }
    $heldMutex = New-Object Threading.Mutex($true, ('Local\QproRuntimeSetup-' + $runtimeKey))
    try { $result = Run-Scenario $case -Update }
    finally { $heldMutex.ReleaseMutex(); $heldMutex.Dispose() }
    Assert-True ($result.ExitCode -ne 0) 'Concurrent setup refused'
    Assert-True ($result.Text.Contains('Another Qpro PC runtime setup is already running')) 'Concurrent setup explains action'
    Assert-Equal $false ($result.Calls.Contains('-m pip')) 'Concurrent setup never installs'
    Assert-Restored $case 'Concurrent setup'

    $case = New-Scenario 'rollback-failed'
    [IO.File]::WriteAllText((Join-Path $case.Root 'fail-requirements'), 'fail')
    $tokens = $null; $parseErrors = $null
    $ast = [Management.Automation.Language.Parser]::ParseInput($setupSource, [ref]$tokens, [ref]$parseErrors)
    $restore = $ast.Find({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Restore-QproRuntime' }, $true)
    $faultedSource = $setupSource.Remove($restore.Extent.StartOffset, $restore.Extent.EndOffset - $restore.Extent.StartOffset).Insert($restore.Extent.StartOffset, 'function Restore-QproRuntime([string]$Backup) { throw "Synthetic locked runtime" }')
    [IO.File]::WriteAllText((Join-Path $case.Source 'setup-runtime.ps1'), $faultedSource)
    $result = Run-Scenario $case -Update
    Assert-True ($result.ExitCode -ne 0) 'Failed rollback returns failure'
    Assert-True ($result.Text.Contains('Recovery also failed: Synthetic locked runtime')) 'Failed rollback has actionable message'
    $backup = @(Get-ChildItem -LiteralPath $case.Shared -Directory -Filter 'runtime-backup-*')
    Assert-Equal 1 $backup.Count 'Failed rollback retains recovery directory'
    Assert-Equal $case.OriginalReceipt ([IO.File]::ReadAllText((Join-Path $backup[0].FullName 'runtime-ready.json'))) 'Failed rollback retains original receipt'
    Assert-Equal $false (Test-Path -LiteralPath (Join-Path $case.Shared 'runtime-ready.json')) 'Failed update has no current success receipt'

    $case = New-Scenario 'foreign-prefix-refused'
    [IO.File]::WriteAllText((Join-Path $case.Root 'wrong-prefix'), 'yes')
    $result = Run-Scenario $case -Update
    Assert-True ($result.ExitCode -ne 0) 'Non-virtual/shared prefix refused'
    Assert-Equal $false ($result.Calls.Contains('-m pip')) 'Foreign prefix not modified'
    Assert-Restored $case 'Foreign prefix'

    foreach ($manifest in @('{}', '{"componentUpdates":{"schema":2,"runtimeRecipe":"a"}}', '{invalid')) {
        $case = New-Scenario ('bad-manifest-' + [Guid]::NewGuid().ToString('N'))
        [IO.File]::WriteAllText((Join-Path $case.Source 'release-manifest.json'), $manifest)
        $result = Run-Scenario $case -Update
        Assert-True ($result.ExitCode -ne 0) 'Missing/invalid recipe refused for update'
        Assert-Equal $false ($result.Calls.Contains('-m pip')) 'Invalid recipe cannot install'
        Assert-Restored $case 'Invalid recipe'
    }

    Write-Host "PASS: $checks PC runtime updater checks. All subprocesses used a synthetic Python executable; no installed runtimes were changed."
    Write-Host "Fixtures retained at $fixture"
} finally {
    foreach ($key in $savedEnvironment.Keys) { [Environment]::SetEnvironmentVariable($key, $savedEnvironment[$key], 'Process') }
}
