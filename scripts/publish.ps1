param(
    [Parameter(Mandatory = $true)]
    [string]$Version,
    [switch]$VersionedOutput,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Windows Installer compares only major.minor.build for upgrades.
if ($Version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
    throw "Version must use three numeric fields (major.minor.build): $Version"
}

$versionParts = $Version.Split('.')
$versionLimits = @(255, 255, 65535)
for ($i = 0; $i -lt $versionParts.Count; $i++) {
    [uint32]$value = 0
    if (-not [uint32]::TryParse($versionParts[$i], [ref]$value) -or $value -gt $versionLimits[$i]) {
        throw "Version field $($i + 1) is outside the MSI limit: $Version"
    }
}

Write-Host ("==> ProductVersion: {0}" -f $Version)

function Assert-InsideRoot {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$Candidate
    )

    $rootFull = [IO.Path]::GetFullPath($Root).TrimEnd('\', '/')
    $candidateFull = [IO.Path]::GetFullPath($Candidate)
    $prefix = $rootFull + [IO.Path]::DirectorySeparatorChar
    if (-not ($candidateFull.Equals($rootFull, [StringComparison]::OrdinalIgnoreCase) -or
              $candidateFull.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase))) {
        throw "Path escaped repository root: $candidateFull"
    }

    return $candidateFull
}

function Get-Sha256 {
    param([Parameter(Mandatory = $true)][string]$Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$solution = Join-Path $root 'DsControl.sln'
$outputName = if ($VersionedOutput) { "publish-$Version" } else { 'publish' }
$artifacts = Assert-InsideRoot -Root $root -Candidate (Join-Path $root "artifacts\$outputName")
if ($VersionedOutput -and (Test-Path -LiteralPath $artifacts)) {
    throw "Versioned output already exists: $artifacts"
}
$serviceOut = Assert-InsideRoot -Root $root -Candidate (Join-Path $artifacts 'service')
$desktopOut = Assert-InsideRoot -Root $root -Candidate (Join-Path $artifacts 'desktop')
$installerProj = Join-Path $root 'installer\DsControl.Installer\DsControl.Installer.wixproj'
$evidenceDir = Assert-InsideRoot -Root $root -Candidate (Join-Path $root 'artifacts\release-evidence')

if (-not (Test-Path -LiteralPath $solution)) {
    throw "Solution not found: $solution"
}

Write-Host "==> Locked restore and build (Release)"
dotnet restore $solution -p:Configuration=Release --locked-mode
if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed with exit code $LASTEXITCODE" }
dotnet restore $installerProj -p:Configuration=Release -p:ProductVersion=$Version --locked-mode
if ($LASTEXITCODE -ne 0) { throw "Installer restore failed with exit code $LASTEXITCODE" }
dotnet build $solution -c Release --no-restore -warnaserror
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }

if (-not $SkipTests) {
    Write-Host "==> Test full solution"
    dotnet test $solution -c Release --no-build --no-restore
    if ($LASTEXITCODE -ne 0) { throw "Tests failed with exit code $LASTEXITCODE" }
} else {
    Write-Host "==> SkipTests enabled"
}

Write-Host "==> Clean publish output: $artifacts"
if ($VersionedOutput) {
    New-Item -ItemType Directory -Path $artifacts | Out-Null
} elseif (Test-Path -LiteralPath $artifacts) {
    Remove-Item -LiteralPath $artifacts -Recurse -Force
}
New-Item -ItemType Directory -Path $serviceOut -Force | Out-Null
New-Item -ItemType Directory -Path $desktopOut -Force | Out-Null
New-Item -ItemType Directory -Path $evidenceDir -Force | Out-Null

Write-Host "==> Publish service -> $serviceOut"
dotnet publish (Join-Path $root 'src\DsControl.Service\DsControl.Service.csproj') `
    -c Release --no-restore `
    -p:Version=$Version `
    -o $serviceOut
if ($LASTEXITCODE -ne 0) { throw "Service publish failed with exit code $LASTEXITCODE" }

Write-Host "==> Publish desktop -> $desktopOut"
dotnet publish (Join-Path $root 'src\DsControl.Desktop\DsControl.Desktop.csproj') `
    -c Release --no-restore `
    -p:Version=$Version `
    -o $desktopOut
if ($LASTEXITCODE -ne 0) { throw "Desktop publish failed with exit code $LASTEXITCODE" }

$serviceExe = Join-Path $serviceOut 'DsControl.Service.exe'
$desktopExe = Join-Path $desktopOut 'DsControl.Desktop.exe'
foreach ($path in @($serviceExe, $desktopExe)) {
    if (-not (Test-Path -LiteralPath $path)) {
        throw "Missing publish output: $path"
    }
}

Write-Host "==> Build MSI (relative PublishRoot avoids space-path DefineConstants issues)"
$msiOut = Assert-InsideRoot -Root $artifacts -Candidate (Join-Path $artifacts 'installer')
dotnet build $installerProj -c Release --no-restore -o $msiOut -p:ProductVersion=$Version "-p:PublishRoot=../../artifacts/$outputName"
if ($LASTEXITCODE -ne 0) { throw "Installer build failed with exit code $LASTEXITCODE" }

# A stale file in another configuration can have a newer timestamp than the current build.
$msiSource = Get-Item -LiteralPath (Join-Path $msiOut 'DsControl.Installer.msi') -ErrorAction Stop
$msiTarget = Join-Path $artifacts ("DsControl-{0}.msi" -f $Version)
Copy-Item -LiteralPath $msiSource.FullName -Destination $msiTarget -Force

$hashes = [ordered]@{
    ServiceExe = Get-Sha256 $serviceExe
    DesktopExe = Get-Sha256 $desktopExe
    Msi        = Get-Sha256 $msiTarget
}

Write-Host ""
Write-Host "Publish complete."
Write-Host ("  Service : {0}" -f $serviceExe)
Write-Host ("  Desktop : {0}" -f $desktopExe)
Write-Host ("  MSI     : {0}" -f $msiTarget)
Write-Host ("  SHA256 Service : {0}" -f $hashes.ServiceExe)
Write-Host ("  SHA256 Desktop : {0}" -f $hashes.DesktopExe)
Write-Host ("  SHA256 MSI     : {0}" -f $hashes.Msi)

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$evidencePath = Join-Path $evidenceDir ("publish-{0}-{1}.txt" -f $Version, $stamp)
@(
    "Version=$Version"
    "GeneratedUtc=$((Get-Date).ToUniversalTime().ToString('o'))"
    "ServiceExe=$serviceExe"
    "DesktopExe=$desktopExe"
    "Msi=$msiTarget"
    "MsiSource=$($msiSource.FullName)"
    "SHA256_Service=$($hashes.ServiceExe)"
    "SHA256_Desktop=$($hashes.DesktopExe)"
    "SHA256_Msi=$($hashes.Msi)"
) | Set-Content -LiteralPath $evidencePath -Encoding UTF8
Write-Host ("  Evidence: {0}" -f $evidencePath)
