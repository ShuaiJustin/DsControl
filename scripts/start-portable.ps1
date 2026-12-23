param(
    [switch]$NoDesktop
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$desktop = Join-Path $root 'artifacts\publish\desktop\DsControl.Desktop.exe'
$service = Join-Path $root 'artifacts\publish\service\DsControl.Service.exe'

if (-not (Test-Path -LiteralPath $desktop)) { throw "Missing portable desktop: $desktop" }
if (-not (Test-Path -LiteralPath $service)) { throw "Missing portable service: $service" }

$running = Get-Process -Name 'DsControl.Service' -ErrorAction SilentlyContinue
if (-not $running) {
    if (Test-Path -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\DsControl Service' -ErrorAction Stop) {
        throw 'DsControl Service is registered. Check the installed Windows service before retrying. Portable startup cancelled.'
    }
    Write-Host "Starting portable service..."
    Start-Process -FilePath $service -WorkingDirectory (Split-Path -Parent $service) -WindowStyle Hidden
    Start-Sleep -Seconds 2
} else {
    Write-Host "Service process already running (pid=$($running.Id -join ','))."
}

if (-not $NoDesktop) {
    Write-Host "Starting portable desktop..."
    Start-Process -FilePath $desktop -WorkingDirectory (Split-Path -Parent $desktop)
}

Write-Host "Portable launch requested."
