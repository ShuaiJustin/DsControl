param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z')]
    [string]$Version,
    [string]$MsiPath,
    [switch]$VersionedOutput,
    [switch]$Install,
    [switch]$SkipUninstall
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Assert-File {
    param([string]$Path, [string]$Label)
    if (-not (Test-Path -LiteralPath $Path)) {
        throw "Missing $Label : $Path"
    }
    Write-Host ("[ok] {0}: {1}" -f $Label, $Path)
}

$root = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
$outputName = if ($VersionedOutput) { "publish-$Version" } else { 'publish' }
$artifacts = Join-Path $root "artifacts\$outputName"
$serviceExe = Join-Path $artifacts 'service\DsControl.Service.exe'
$desktopExe = Join-Path $artifacts 'desktop\DsControl.Desktop.exe'

if (-not $MsiPath) {
    $MsiPath = Join-Path $artifacts ("DsControl-{0}.msi" -f $Version)
}

Write-Host "==> Validate publish outputs"
Assert-File $serviceExe 'Service EXE'
Assert-File $desktopExe 'Desktop EXE'
Assert-File $MsiPath 'MSI'

$serviceInfo = Get-Item -LiteralPath $serviceExe
$desktopInfo = Get-Item -LiteralPath $desktopExe
$msiInfo = Get-Item -LiteralPath $MsiPath

foreach ($exe in @($serviceInfo, $desktopInfo)) {
    if ($exe.VersionInfo.FileVersion -ne "$Version.0") { throw "Unexpected version: $($exe.FullName)" }
}
if ($serviceInfo.Length -lt 1MB) { throw "Service EXE unexpectedly small: $($serviceInfo.Length) bytes" }
if ($desktopInfo.Length -lt 1MB) { throw "Desktop EXE unexpectedly small: $($desktopInfo.Length) bytes" }
if ($msiInfo.Length -lt 1MB) { throw "MSI unexpectedly small: $($msiInfo.Length) bytes" }

Write-Host ("[ok] sizes service={0:N0} desktop={1:N0} msi={2:N0}" -f $serviceInfo.Length, $desktopInfo.Length, $msiInfo.Length)
Write-Host ("[ok] SHA256 service={0}" -f (Get-FileHash -LiteralPath $serviceExe -Algorithm SHA256).Hash)
Write-Host ("[ok] SHA256 desktop={0}" -f (Get-FileHash -LiteralPath $desktopExe -Algorithm SHA256).Hash)
Write-Host ("[ok] SHA256 msi={0}" -f (Get-FileHash -LiteralPath $MsiPath -Algorithm SHA256).Hash)

# Administrative install extract (no service registration) works without full product install privileges on some systems;
# prefer true install when -Install is passed and process is elevated.
$extractDir = Join-Path $artifacts ("msi-extract-{0}-{1}" -f $Version, [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $extractDir | Out-Null

Write-Host "==> Administrative extract (file payload smoke)"
$extractArgs = @('/a', "`"$MsiPath`"", "TARGETDIR=`"$extractDir`"", '/qn', '/norestart')
$extractProc = Start-Process -FilePath 'msiexec.exe' -ArgumentList $extractArgs -Wait -PassThru -NoNewWindow
if ($extractProc.ExitCode -ne 0) {
    throw "msiexec /a extract failed with exit code $($extractProc.ExitCode)"
} else {
    $extractedDesktop = Get-ChildItem -LiteralPath $extractDir -Recurse -Filter 'DsControl.Desktop.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
    $extractedService = Get-ChildItem -LiteralPath $extractDir -Recurse -Filter 'DsControl.Service.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $extractedDesktop) { throw "Extracted MSI missing DsControl.Desktop.exe under $extractDir" }
    if (-not $extractedService) { throw "Extracted MSI missing DsControl.Service.exe under $extractDir" }
    $publishedDesktopHash = (Get-FileHash -LiteralPath $desktopExe -Algorithm SHA256).Hash
    $publishedServiceHash = (Get-FileHash -LiteralPath $serviceExe -Algorithm SHA256).Hash
    $extractedDesktopHash = (Get-FileHash -LiteralPath $extractedDesktop.FullName -Algorithm SHA256).Hash
    $extractedServiceHash = (Get-FileHash -LiteralPath $extractedService.FullName -Algorithm SHA256).Hash
    if ($extractedDesktopHash -ne $publishedDesktopHash) { throw "Extracted Desktop EXE hash does not match publish output" }
    if ($extractedServiceHash -ne $publishedServiceHash) { throw "Extracted Service EXE hash does not match publish output" }
    Write-Host ("[ok] extracted desktop: {0}" -f $extractedDesktop.FullName)
    Write-Host ("[ok] extracted service: {0}" -f $extractedService.FullName)
    Write-Host "[ok] extracted executable hashes match publish outputs"
    $guides = @{ '快速开始.md' = 'quick-start.md'; '备份恢复.md' = '备份恢复.md' }
    foreach ($guide in $guides.GetEnumerator()) {
        $source = Join-Path $root ("docs\user\" + $guide.Value)
        $extracted = Join-Path $extractedDesktop.DirectoryName ("docs\" + $guide.Key)
        Assert-File $extracted 'Installed guide'
        if ((Get-FileHash -LiteralPath $source).Hash -ne (Get-FileHash -LiteralPath $extracted).Hash) {
            throw "Extracted guide does not match source: $($guide.Key)"
        }
    }
}

if (-not $Install) {
    Write-Host ""
    Write-Host "Payload validation complete (no silent install)."
    Write-Host "For full service install/uninstall smoke, re-run elevated:"
    $outputFlag = if ($VersionedOutput) { ' -VersionedOutput' } else { '' }
    Write-Host ("  powershell -File scripts/test-installer.ps1 -Version {0}{1} -Install" -f $Version, $outputFlag)
    exit 0
}

if (-not (Test-IsAdministrator)) {
    throw "Silent install requires an elevated PowerShell session. Re-run as Administrator with -Install."
}

$programFilesInstall = Join-Path ${env:ProgramFiles} 'DsControl'
$programDataRoot = Join-Path $env:ProgramData 'DsControl'
$marker = Join-Path $programDataRoot 'data\installer-smoke-marker.txt'

Write-Host "==> Silent install"
$installProc = Start-Process -FilePath 'msiexec.exe' -ArgumentList @('/i', "`"$MsiPath`"", '/qn', '/norestart') -Wait -PassThru -NoNewWindow
if ($installProc.ExitCode -ne 0) {
    throw "msiexec /i failed with exit code $($installProc.ExitCode)"
}

Assert-File (Join-Path $programFilesInstall 'DsControl.Desktop.exe') 'Installed Desktop EXE'
Assert-File (Join-Path $programFilesInstall 'DsControl.Service.exe') 'Installed Service EXE'

$svc = Get-Service -Name 'DsControl Service' -ErrorAction Stop
Write-Host ("[ok] service status={0} startType={1}" -f $svc.Status, $svc.StartType)

$cim = Get-CimInstance -ClassName Win32_Service -Filter "Name='DsControl Service'"
if (-not $cim) { throw "Win32_Service lookup failed for 'DsControl Service'" }
Write-Host ("[ok] service account={0}" -f $cim.StartName)
if ($cim.StartName -notmatch 'LocalService|LOCAL SERVICE') {
    throw "Service account expected LocalService, got: $($cim.StartName)"
}

foreach ($dir in @(
    $programDataRoot,
    (Join-Path $programDataRoot 'data'),
    (Join-Path $programDataRoot 'backups'),
    (Join-Path $programDataRoot 'logs')
)) {
    if (-not (Test-Path -LiteralPath $dir)) {
        throw "Missing ProgramData folder: $dir"
    }
    Write-Host ("[ok] ProgramData folder: {0}" -f $dir)
}

New-Item -ItemType Directory -Path (Split-Path -Parent $marker) -Force | Out-Null
Set-Content -LiteralPath $marker -Value ("smoke {0}" -f (Get-Date).ToString('o')) -Encoding UTF8
Write-Host ("[ok] wrote retention marker: {0}" -f $marker)

if (-not $SkipUninstall) {
    Write-Host "==> Silent uninstall"
    $uninstallProc = Start-Process -FilePath 'msiexec.exe' -ArgumentList @('/x', "`"$MsiPath`"", '/qn', '/norestart') -Wait -PassThru -NoNewWindow
    if ($uninstallProc.ExitCode -ne 0) {
        throw "msiexec /x failed with exit code $($uninstallProc.ExitCode)"
    }

    if (Get-Service -Name 'DsControl Service' -ErrorAction SilentlyContinue) {
        throw "Service still present after uninstall"
    }
    Write-Host "[ok] service removed"

    if (Test-Path -LiteralPath (Join-Path $programFilesInstall 'DsControl.Desktop.exe')) {
        throw "Desktop EXE still present after uninstall"
    }
    Write-Host "[ok] program files binaries removed (or install dir cleaned)"

    if (-not (Test-Path -LiteralPath $marker)) {
        throw "ProgramData marker missing after uninstall; data must be retained"
    }
    Write-Host "[ok] ProgramData retained after uninstall"
}

Write-Host ""
Write-Host "Installer smoke checks passed."
