[CmdletBinding()]
param(
    [switch]$SkipRestore
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

function Invoke-DotNetStep {
    param(
        [Parameter(Mandatory)] [string]$Name,
        [Parameter(Mandatory)] [string[]]$Arguments
    )

    Write-Host "==> $Name"
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Name failed with exit code $LASTEXITCODE."
    }
}

Push-Location $repoRoot
try {
    if (-not $SkipRestore) {
        Invoke-DotNetStep 'Locked restore' @(
            'restore', 'DsControl.sln', '-p:Configuration=Release', '--locked-mode'
        )
    }

    Invoke-DotNetStep 'Release build' @(
        'build', 'DsControl.sln', '-c', 'Release', '--no-restore', '-warnaserror'
    )
    Invoke-DotNetStep 'Full Phase 2 test suite' @(
        'test', 'DsControl.sln', '-c', 'Release', '--no-build', '--no-restore'
    )

    Write-Host 'Phase 2 verification passed.' -ForegroundColor Green
}
finally {
    Pop-Location
}
