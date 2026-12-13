# Public generated pose cards are indexed explicitly; never recursively copy
# nearby render intermediates, personal recordings or Blender source files.
function Get-QproCalibrationPoseFiles([string]$SourceRoot) {
    $folder = Join-Path $SourceRoot 'calibration-poses'
    $indexPath = Join-Path $folder 'index.json'
    foreach ($path in @($folder, $indexPath)) {
        $item = Get-Item -LiteralPath $path -Force -ErrorAction Stop
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Calibration pose assets cannot use linked paths: $path"
        }
    }
    $index = [IO.File]::ReadAllText($indexPath) | ConvertFrom-Json
    if ($index.schemaVersion -ne 1 -or $null -eq $index.poses -or
        $index.poses -isnot [System.Management.Automation.PSCustomObject]) {
        throw 'Calibration pose index requires schemaVersion 1 and a poses object.'
    }
    $poses = @($index.poses.PSObject.Properties)
    if ($poses.Count -eq 0) { throw 'Calibration pose index has no cards.' }
    if ($index.imageSha256 -isnot [System.Management.Automation.PSCustomObject]) {
        throw 'Calibration pose index is missing image checksums.'
    }
    'calibration-poses\index.json'
    $images = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($pose in $poses | Sort-Object Name) {
        if ($pose.Name -cnotmatch '^[0-9a-f]{24}$' -or $pose.Value -isnot [string] -or
            $pose.Value -cnotmatch '^[0-9a-f]{24}\.(png|jpg|jpeg)$') {
            throw "Calibration pose entries must map a 24-character key to a generated image basename: $($pose.Name)"
        }
        if (-not $images.Add($pose.Value)) { continue }
        $image = Get-Item -LiteralPath (Join-Path $folder $pose.Value) -Force -ErrorAction Stop
        if ($image.PSIsContainer -or $image.Length -eq 0 -or
            ($image.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Calibration pose image must be a nonempty ordinary file: $($pose.Value)"
        }
        $expected = $index.imageSha256.PSObject.Properties[$pose.Value].Value
        if ($expected -cnotmatch '^[0-9a-f]{64}$' -or
            (Get-FileHash -LiteralPath $image.FullName -Algorithm SHA256).Hash -ne $expected) {
            throw "Calibration pose image does not match its checksum: $($pose.Value)"
        }
        Join-Path 'calibration-poses' $pose.Value
    }
    if (@($index.imageSha256.PSObject.Properties).Count -ne $images.Count) {
        throw 'Calibration pose checksums include unused images.'
    }
}
