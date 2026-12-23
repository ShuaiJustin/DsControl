#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d{1,3}\.\d{1,3}\.\d{1,5}\z')][string]$Version,
    [Parameter(Mandatory)][ValidateLength(1, 4000)][string]$Notes,
    [ValidatePattern('^\d{1,3}\.\d{1,3}\.\d{1,5}\z')][string]$PreviousVersion
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$folder = Join-Path $root "artifacts/publish-$Version"
$msi = Get-Item -LiteralPath (Join-Path $folder "DsControl-$Version.msi")
$manifest = Join-Path $folder 'update.json'
if (Test-Path -LiteralPath $manifest) { throw 'Refusing to replace an existing signed release.' }
if ([string]::IsNullOrWhiteSpace($Notes)) { throw 'Release notes required.' }

function Get-ProductVersion([string]$Path) {
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $db = $installer.OpenDatabase($Path, 0)
    $properties = @{}
    $view = $db.OpenView('SELECT #Property#, #Value# FROM #Property#'.Replace('#',[char]96))
    [void]$view.Execute()
    while ($null -ne ($row = $view.Fetch())) { $properties[$row.StringData(1)] = $row.StringData(2) }
    [void]$view.Close()
    if ($properties.UpgradeCode -ne '{B8E6F4A2-9C1D-4E5F-8A7B-2D3C4E5F6A7B}') { throw 'Wrong product.' }
    return $properties.ProductVersion
}

if ((Get-ProductVersion $msi.FullName) -cne $Version -or $msi.Length -gt 512MB) { throw 'MSI version or size mismatch.' }
$release = [ordered]@{
    version = $Version
    notes = $Notes.Trim()
    size = $msi.Length
    sha256 = (Get-FileHash -LiteralPath $msi.FullName).Hash
}

if ($PreviousVersion) {
    $from = $PreviousVersion
    if ([version]$from -ge [version]$Version) { throw 'An earlier version is required.' }
    $base = Join-Path $root "artifacts/publish-$from"
    $desktop = Get-Item -LiteralPath (Join-Path $base 'desktop/DsControl.Desktop.exe')
    $service = Get-Item -LiteralPath (Join-Path $base 'service/DsControl.Service.exe')
    foreach ($exe in @($desktop, $service)) {
        if ($exe.VersionInfo.FileVersion -cne "$from.0") { throw 'Base executable version mismatch.' }
    }
    $delta = Join-Path $folder "DsControl-$from-to-$Version.delta"
    if (Test-Path -LiteralPath $delta) { throw 'Delta file already exists.' }
    Add-Type -Path @((Join-Path $PSScriptRoot 'PackageDelta.cs'), (Join-Path $root 'src/DsControl.Desktop/Updates/DeltaPatch.cs'))
    $check = Join-Path $folder ([guid]::NewGuid().ToString('N') + '.verify')
    try {
        [DsControl.Desktop.Updates.PackageDelta]::Create($desktop.FullName, $service.FullName, $msi.FullName, $delta, $check)
        if ((Get-FileHash -LiteralPath $check).Hash -ne $release.sha256) { throw 'Delta verification failed.' }
        $length = (Get-Item -LiteralPath $delta).Length
        if ($length -lt $msi.Length * 0.9) {
            $release.delta = [ordered]@{
                from = $from
                desktopSha256 = (Get-FileHash -LiteralPath $desktop.FullName).Hash
                serviceSha256 = (Get-FileHash -LiteralPath $service.FullName).Hash
                size = $length
                sha256 = (Get-FileHash -LiteralPath $delta).Hash
            }
            Write-Host "Verified delta $from -> $Version ($length / $($msi.Length) bytes)"
        } else {
            Write-Host 'Less than 10% savings. Publishing full MSI only.'
        }
    } finally {
        if (Test-Path -LiteralPath $check) { Remove-Item -LiteralPath $check }
        if (!$release.Contains('delta') -and (Test-Path -LiteralPath $delta)) { Remove-Item -LiteralPath $delta }
    }
}

# Use a persisted Windows signing key. Never create a replacement implicitly.
$key = [Security.Cryptography.CngKey]::Open('ShuaiJustin.DsControl.Release.v1')
$signer = $null
try {
    $signer = [Security.Cryptography.ECDsaCng]::new($key)
    $public = [Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo())
    $source = Get-Content -LiteralPath (Join-Path $root 'src/DsControl.Desktop/Updates/UpdateFeed.cs') -Raw
    if (!$source.Contains('PublicKey = "' + $public + '"')) { throw 'Signing key does not match the application.' }
    $payload = ConvertTo-Json -InputObject $release -Compress -Depth 4
    $signature = $signer.SignData([Text.Encoding]::UTF8.GetBytes($payload), [Security.Cryptography.HashAlgorithmName]::SHA256)
    $json = '{"release":' + $payload + ',"signature":"' + [Convert]::ToBase64String($signature) + '"}'
    [IO.File]::WriteAllText($manifest, $json)
    Write-Host "Signed $manifest"
} finally {
    if ($null -ne $signer) { $signer.Dispose() }
    $key.Dispose()
}
