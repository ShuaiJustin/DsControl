[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$publishRoot = Join-Path $repoRoot 'artifacts\phase1\publish'

Push-Location $repoRoot
try {
    dotnet restore DsControl.sln -p:Configuration=Release --locked-mode
    if ($LASTEXITCODE -ne 0) { throw "Locked restore failed with exit code $LASTEXITCODE." }

    dotnet build DsControl.sln -c Release --no-restore -warnaserror
    if ($LASTEXITCODE -ne 0) { throw "Release build failed with exit code $LASTEXITCODE." }

    dotnet test DsControl.sln -c Release --no-build --no-restore --collect:'XPlat Code Coverage'
    if ($LASTEXITCODE -ne 0) { throw "Test suite failed with exit code $LASTEXITCODE." }

    dotnet publish src\DsControl.Service -c Release --self-contained false --no-restore -o (Join-Path $publishRoot 'service')
    if ($LASTEXITCODE -ne 0) { throw "Service publish failed with exit code $LASTEXITCODE." }

    dotnet publish src\DsControl.Desktop -c Release --self-contained false --no-restore -o (Join-Path $publishRoot 'desktop')
    if ($LASTEXITCODE -ne 0) { throw "Desktop publish failed with exit code $LASTEXITCODE." }

    Write-Host "Phase 1 verification passed. Publish output: $publishRoot"
}
finally {
    Pop-Location
}
