param([string]$FixtureRoot = (Join-Path $PSScriptRoot 'artifacts\release-metadata-fixtures'), [string]$Dotnet = '')

$ErrorActionPreference = 'Stop'
function Import-PureFunction([string]$Path, [string]$Name) {
    $tokens = $null; $parseErrors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count) { throw ($parseErrors | Out-String) }
    $definition = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $Name }, $true)
    if ($null -eq $definition) { throw "Missing pure helper: $Name" }
    . ([scriptblock]::Create('function global:' + $definition.Extent.Text.Substring('function '.Length)))
}
foreach ($name in @('Initialize-QproSourcePathNative', 'Test-QproSourceReparseTag',
    'Get-QproSourcePathItem', 'Assert-QproSourceAncestors', 'Assert-QproReadableSourcePath', 'Get-QproModuleVersion')) {
    Import-PureFunction (Join-Path $PSScriptRoot 'vrcft-module-installation.ps1') $name
}
Import-PureFunction (Join-Path $PSScriptRoot 'build-github-source.ps1') 'Get-QproPublicTestSources'
. (Join-Path $PSScriptRoot 'tools\calibration-pose-assets.ps1')

$fixtureParent = [System.IO.Path]::GetFullPath($FixtureRoot).TrimEnd('\', '/')
$fixture = Join-Path $fixtureParent ('metadata-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture -Force | Out-Null
$checks = 0
function Assert-Equal($Expected, $Actual, [string]$Context) {
    if ($Expected -ne $Actual) { throw "$Context expected '$Expected', found '$Actual'" }
    $script:checks++
}
function Assert-Rejected([scriptblock]$Action, [string]$Context) {
    $rejected = $false
    try { & $Action | Out-Null } catch { $rejected = $true }
    if (-not $rejected) { throw "Accepted $Context" }
    $script:checks++
}
try {
    $poseFolder = Join-Path $fixture 'calibration-poses'
    New-Item -ItemType Directory -Path $poseFolder | Out-Null
    $poseKey = '0123456789abcdef01234567'
    $poseIndex = Join-Path $poseFolder 'index.json'
    $poseImage = Join-Path $poseFolder ($poseKey + '.png')
    [IO.File]::WriteAllBytes($poseImage, [byte[]]@(137, 80, 78, 71))
    [IO.File]::WriteAllText((Join-Path $poseFolder 'private.qpcap'), 'Never exported')
    [IO.File]::WriteAllText((Join-Path $poseFolder 'unlisted.png'), 'Never exported')
    $poseHash = (Get-FileHash -LiteralPath $poseImage -Algorithm SHA256).Hash.ToLowerInvariant()
    $indexStart = '{"schemaVersion":1,"imageSha256":{"' + $poseKey + '.png":"' + $poseHash + '"},"poses":{'
    [IO.File]::WriteAllText($poseIndex, ($indexStart + '"' + $poseKey + '":"' + $poseKey + '.png"}}'))
    $poseFiles = @(Get-QproCalibrationPoseFiles $fixture)
    Assert-Equal 2 $poseFiles.Count 'Pose inventory exports only its index and named image'
    Assert-Equal $true ($poseFiles -contains ('calibration-poses\' + $poseKey + '.png')) 'Pose image retains portable runtime path'
    Assert-Equal $false ([bool]($poseFiles | Where-Object { $_ -match 'private|unlisted' })) 'Unlisted/private adjacent files excluded'
    [IO.File]::WriteAllText($poseIndex, ($indexStart + '"' + $poseKey + '":"' + $poseKey + '.png","abcdef0123456789abcdef01":"' + $poseKey + '.png"}}'))
    Assert-Equal 2 @(Get-QproCalibrationPoseFiles $fixture).Count 'Shared effective poses copy a single generated image'
    [IO.File]::WriteAllBytes($poseImage, [byte[]]@(137, 80, 78, 72))
    Assert-Rejected { Get-QproCalibrationPoseFiles $fixture } 'Mismatched pose image checksum'
    [IO.File]::WriteAllBytes($poseImage, [byte[]]@(137, 80, 78, 71))
    foreach ($invalidPoseValue in @('../private.png', ($poseKey + '.npy'), 'elsewhere.png')) {
        [IO.File]::WriteAllText($poseIndex, ($indexStart + '"' + $poseKey + '":"' + $invalidPoseValue + '"}}'))
        Assert-Rejected { Get-QproCalibrationPoseFiles $fixture } 'Unsafe or mismatched pose image reference'
    }
    [IO.File]::WriteAllText($poseIndex, '{"schemaVersion":1,"poses":{}}')
    Assert-Rejected { Get-QproCalibrationPoseFiles $fixture } 'Empty pose catalogue'
    $actualPoseFiles = @(Get-QproCalibrationPoseFiles $PSScriptRoot)
    Assert-Equal $true ($actualPoseFiles.Count -gt 1) 'Public generated pose catalogue is present'
    $releaseVersion = Get-QproModuleVersion $PSScriptRoot
    $releaseManifest = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'release-manifest.json')) | ConvertFrom-Json
    Assert-Equal 'direct-vrchat-osc' $releaseManifest.faceOutput 'Direct release manifest identifies embedded face output for the Hub updater'
    $moduleProject = Join-Path $PSScriptRoot 'vrcft-gaze-bridge\Qpro.GazeBridge.csproj'
    $hubProject = [xml][IO.File]::ReadAllText((Join-Path $PSScriptRoot 'qpro-hub\QproFaceTracking.Hub.csproj'))
    $moduleXml = [xml][IO.File]::ReadAllText($moduleProject)
    $template = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'vrcft-gaze-bridge\module.json')) | ConvertFrom-Json
    Assert-Equal $releaseVersion ([string]$hubProject.SelectSingleNode('/Project/PropertyGroup/Version').InnerText) 'Hub development version'
    Assert-Equal $releaseVersion ([string]@($moduleXml.Project.PropertyGroup | Where-Object Version)[0].Version) 'Module development version'
    Assert-Equal $releaseVersion $template.Version 'Standalone module template version'
    Assert-Equal ("Qpro Companion " + [char]0x2014 + ' Virtual Desktop') $template.ModuleName 'Standalone module display name'
    $builder = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'build-release.ps1'))
    Assert-Equal $true ([regex]::IsMatch($builder, '(?m)^if \(\$legacySdkRoot\) \{\s+Write-Host[^\r\n]+\s+& \$dotnet build .*Qpro\.GazeBridge\.csproj.*"-p:Version=\$Version"')) 'Legacy module build requires an explicit SDK and uses the Hub release version'
    $installer = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'install-vrcft-eye-bridge.ps1'))
    Assert-Equal $true ($installer.Contains('"-p:Version=$QproModuleVersion"')) 'Rebuild uses the packaged release version'
    $moduleSource = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'vrcft-gaze-bridge\TrackingModule.cs'))
    Assert-Equal $true ($moduleSource.Contains('"Qpro Companion \u2014 Steam Link"') -and
        $moduleSource.Contains('"Qpro Companion \u2014 Virtual Desktop"') -and -not $moduleSource.Contains('pupil v0.7')) 'Runtime module display names match the cards'
    if ($Dotnet) {
        foreach ($selectedVersion in @('2.4.7', '9.3.1')) {
            $generated = Join-Path $fixture ('module-' + $selectedVersion)
            $buildOutput = & $Dotnet msbuild $moduleProject -nologo -target:WriteModuleMetadata "-p:Version=$selectedVersion" "-p:OutputPath=$generated/" 2>&1
            if ($LASTEXITCODE -ne 0) { throw ($buildOutput -join "`n") }
            $generatedCard = [IO.File]::ReadAllText((Join-Path $generated 'module.json')) | ConvertFrom-Json
            Assert-Equal $selectedVersion $generatedCard.Version 'Generated module card uses selected MSBuild version'
            Assert-Equal $template.ModuleId $generatedCard.ModuleId 'Metadata generation preserves module GUID'
            Assert-Equal $template.ModuleName $generatedCard.ModuleName 'Metadata generation preserves module name'
            Assert-Equal 1 @(Get-ChildItem -LiteralPath $generated -File -Recurse).Count 'Metadata-only target produces no DLL or ZIP'
        }
    }
    $runtime = Join-Path $fixture 'QproRuntime'
    New-Item -ItemType Directory -Path $runtime | Out-Null
    Import-PureFunction (Join-Path $PSScriptRoot 'build-release.ps1') 'Get-QproPrebuiltLegacyModule'
    $legacyRelativePath = 'vrcft-gaze-bridge\bin\Release\net10.0\Qpro.GazeBridge.dll'
    $legacyModule = Join-Path $runtime $legacyRelativePath
    $legacyChecksum = Join-Path $fixture 'SHA256SUMS.txt'
    Assert-Equal $false ([bool](Get-QproPrebuiltLegacyModule $runtime $legacyRelativePath)) 'The legacy bridge is optional in a clean asset root'
    New-Item -ItemType Directory -Path (Split-Path -Parent $legacyModule) -Force | Out-Null
    [IO.File]::WriteAllText($legacyModule, 'Synthetic non-module fixture')
    Assert-Equal $false ([bool](Get-QproPrebuiltLegacyModule $runtime $legacyRelativePath)) 'Legacy binary without a package receipt is skipped'
    $archivePath = 'QproRuntime/' + $legacyRelativePath.Replace('\', '/')
    [IO.File]::WriteAllText($legacyChecksum, ('0' * 64) + "  $archivePath")
    Assert-Rejected { Get-QproPrebuiltLegacyModule $runtime $legacyRelativePath } 'Legacy binary checksum mismatch'
    [IO.File]::WriteAllText($legacyChecksum, (Get-FileHash -LiteralPath $legacyModule).Hash + "  $archivePath")
    Assert-Rejected { Get-QproPrebuiltLegacyModule $runtime $legacyRelativePath } 'Checksum-matching fixture without a Qpro assembly identity'

    Assert-Equal '3.0.0' (Get-QproModuleVersion $runtime) 'Explicit development fallback'
    Assert-Equal '9.3.1' (Get-QproModuleVersion $runtime '9.3.1') 'Selected development fallback'
    Assert-Rejected { Get-QproModuleVersion $runtime 'bad' } 'Malformed development version'
    $manifestPath = Join-Path $runtime 'release-manifest.json'
    Import-PureFunction (Join-Path $PSScriptRoot 'build-release.ps1') 'Test-QproAssetBackupManifest'
    [System.IO.File]::WriteAllText($manifestPath, '{"name":"QproFaceTracking","version":"2.4.7"}')
    Assert-Equal '2.4.7' (Get-QproModuleVersion $runtime) 'Packaged module card version'
    Assert-Equal $false (Test-QproAssetBackupManifest $runtime) 'A historical module alone does not support switching output'
    [IO.File]::WriteAllText($manifestPath, '{"name":"QproFaceTracking","version":"3.0.4","vrcftBackupBundled":true}')
    Assert-Rejected { Test-QproAssetBackupManifest $runtime } 'Missing checksum for the backup capability declaration'
    [IO.File]::WriteAllText($legacyChecksum, (Get-FileHash -LiteralPath $manifestPath).Hash + '  QproRuntime/release-manifest.json')
    Assert-Equal $true (Test-QproAssetBackupManifest $runtime) 'Checksummed backup support can be carried forward'
    [IO.File]::AppendAllText($manifestPath, ' ')
    Assert-Rejected { Test-QproAssetBackupManifest $runtime } 'Changed backup declaration with a stale checksum'
    foreach ($payload in @('{invalid', '{}', '{"name":"Other","version":"2.4.7"}',
        '{"name":"QproFaceTracking","version":214}', '{"name":"QproFaceTracking","version":"v2.4.7"}',
        '{"name":"QproFaceTracking","version":"2.4.7-rc1"}', '{"name":"QproFaceTracking","version":"02.4.7"}',
        '{"name":"QproFaceTracking","version":"2.4.7.0"}', '{"name":"QproFaceTracking","version":"99999999999.4.7"}',
        '[{"name":"QproFaceTracking","version":"2.4.7"}]')) {
        [System.IO.File]::WriteAllText($manifestPath, $payload)
        Assert-Rejected { Get-QproModuleVersion $runtime } "Malformed packaged manifest: $payload"
    }
    [System.IO.File]::WriteAllText($manifestPath, (' ' * 65537))
    Assert-Rejected { Get-QproModuleVersion $runtime } 'Oversized manifest'

    $expectedSources = @(
        'tests\hub-action-feedback\HubActionFeedbackTests.csproj', 'tests\hub-action-feedback\Program.cs',
        'tests\hub-adb\HubAdbTests.csproj', 'tests\hub-adb\Program.cs',
        'tests\hub-compatibility\HubCompatibilityTests.csproj', 'tests\hub-compatibility\Program.cs',
        'tests\hub-lifecycle\HubLifecycleTests.csproj', 'tests\hub-lifecycle\Program.cs',
        'tests\hub-modules\HubModuleTests.csproj', 'tests\hub-modules\Program.cs',
        'tests\hub-update-apply\HubUpdateApplyTests.csproj', 'tests\hub-update-apply\Program.cs',
        'tests\hub-updates\HubUpdateTests.csproj', 'tests\hub-updates\Program.cs',
        'tests\hub-updater-lifetime\HubUpdaterLifetimeTests.csproj', 'tests\hub-updater-lifetime\Program.cs',
        'tests\hub-update-dialog\HubUpdateDialogTests.csproj', 'tests\hub-update-dialog\Program.cs',
        'tests\hub-component-updates\HubComponentUpdateTests.csproj', 'tests\hub-component-updates\Program.cs',
        'tests\check-release-zip.py', 'tests\test-release-package.ps1', 'tests\README.md', 'tests\helper.ps1')
    $excludedSources = @('tests\hub-updates\bin\Program.cs', 'tests\hub-updates\obj\Generated.cs',
        'tests\artifacts\private.cs', 'tests\captures\capture.py', 'tests\training\train.py',
        'tests\private\private.md', 'tests\__pycache__\module.py', 'tests\hub-updates\recording.qpcap',
        'tests\hub-updates\private-metadata.json', 'tests\hub-updates\model.pt')
    foreach ($relative in @($expectedSources) + @($excludedSources)) {
        $path = Join-Path $fixture $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force | Out-Null
        [System.IO.File]::WriteAllText($path, 'Synthetic fixture')
    }
    $export = @(Get-QproPublicTestSources $fixture)
    foreach ($relative in $expectedSources) { Assert-Equal $true ($export -contains $relative) "Export $relative" }
    foreach ($relative in $excludedSources) { Assert-Equal $false ($export -contains $relative) "Exclude $relative" }
    Assert-Equal $expectedSources.Count $export.Count 'Public source count'
    $actualProjects = @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'tests') -Directory |
        ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -File -Filter '*.csproj' })
    $actualExport = @(Get-QproPublicTestSources $PSScriptRoot)
    foreach ($project in $actualProjects) {
        $relative = $project.FullName.Substring($PSScriptRoot.Length + 1)
        Assert-Equal $true ($actualExport -contains $relative) 'Every current regression project exported'
    }
    $tokens = $null; $parseErrors = $null
    $sourceAst = [System.Management.Automation.Language.Parser]::ParseFile(
        (Join-Path $PSScriptRoot 'build-github-source.ps1'), [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count) { throw ($parseErrors | Out-String) }
    $inventory = $sourceAst.Find({ param($node)
        $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and $node.Left.Extent.Text -eq '$sourceFiles'
    }, $true)
    if ($null -eq $inventory) { throw 'Missing public source inventory.' }
    $listedSources = @($inventory.Right.FindAll({ param($node)
        $node -is [System.Management.Automation.Language.StringConstantExpressionAst]
    }, $true) | ForEach-Object Value)
    foreach ($shared in Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'shared') -File -Filter '*.cs') {
        Assert-Equal $true ($listedSources -contains ('shared\' + $shared.Name)) 'Every shared C# dependency exported'
    }
    foreach ($required in @('test_rocm_environment_isolation.ps1', 'test_vrcft_module_preflight.ps1',
        'tools\calibration-pose-assets.ps1', 'tools\render-calibration-poses.py',
        'camera-transport-recovery.ps1', 'test_camera_transport_recovery.ps1', 'test_camera_transport_status.py',
        'test_relay_listener_startup.ps1', 'test_wireless_camera_identity.ps1',
        'release-package.ps1', 'companion_lifecycle.py', 'test_companion_launcher.ps1', 'vd-label-bridge\VirtualDesktopFaceMap.cs',
        'RELEASE_NOTES_V3.0.2.md', 'RELEASE_NOTES_V3.0.3.md', 'RELEASE_NOTES_V3.0.4.md', 'RELEASE_NOTES_V3.1.0.md')) {
        Assert-Equal $true ($listedSources -contains $required) "Public regression inventory: $required"
    }
    Assert-Equal $true ($actualExport -contains 'tests\test-release-package.ps1') 'Release ZIP regression exported with its helper'
    $privateSource = Join-Path $fixture 'external-private-source'
    New-Item -ItemType Directory -Path $privateSource | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $privateSource 'private.cs'), 'Private fixture must stay out of export')
    $link = Join-Path $fixture 'tests\linked-source'
    try {
        $linkCreated = $false
        try {
            New-Item -ItemType Junction -Path $link -Target $privateSource | Out-Null
            $linkCreated = $true
        } catch {
            Write-Host "SKIP: this environment cannot create the optional junction fixture ($($_.Exception.Message))."
        }
        if ($linkCreated) { Assert-Rejected { Get-QproPublicTestSources $fixture } 'Linked test source directory' }
    } finally {
        if (Test-Path -LiteralPath $link) {
            if ((Get-Item -LiteralPath $link -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                # Windows PowerShell 5.1 Remove-Item can throw on a junction.
                # Delete only the link, without traversing its target.
                [IO.Directory]::Delete($link, $false)
            } else { throw 'The source-export fixture link became an ordinary path.' }
        }
    }
    Write-Host "Release metadata/source fixtures passed: $checks checks. No module was installed and no release was built."
} finally {
    $full = [System.IO.Path]::GetFullPath($fixture)
    if (-not $full.StartsWith($fixtureParent + '\', [StringComparison]::OrdinalIgnoreCase) -or
        (Split-Path -Leaf $full) -notmatch '^metadata-[0-9a-f]{32}$') { throw 'Unsafe metadata fixture cleanup.' }
    Remove-Item -LiteralPath $full -Recurse -Force
}
