<#
.SYNOPSIS
  Offline hit-rate calibration for Pump/Dump Leading snapshot archive.

.EXAMPLE
  .\scripts\Invoke-PumpDumpCalibration.ps1
  .\scripts\Invoke-PumpDumpCalibration.ps1 -LookbackDays 14 -HorizonMinutes 60 -Sweep
#>
[CmdletBinding()]
param(
    [string]$SnapshotDir = "C:\FundingArbitrageSignalsBot\data\snapshots\pump_dump",
    [int]$LookbackDays = 14,
    [int]$HorizonMinutes = 60,
    [decimal]$MinMovePct = 1.5,
    [switch]$Sweep
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$cliProj = Join-Path $repoRoot "project\Tools\PumpDumpCalibrationCli\PumpDumpCalibrationCli.csproj"

if (-not (Test-Path $cliProj)) {
    throw "CLI project not found: $cliProj"
}

if (-not (Test-Path $SnapshotDir)) {
    New-Item -ItemType Directory -Force -Path $SnapshotDir | Out-Null
    Write-Host "Created empty snapshot dir: $SnapshotDir"
}

$files = @(Get-ChildItem -Path $SnapshotDir -Filter "snapshots_*.csv" -ErrorAction SilentlyContinue)
Write-Host "Snapshot files: $($files.Count) in $SnapshotDir"
if ($files.Count -eq 0) {
    Write-Host ""
    Write-Host "No snapshots yet. Wire PumpDumpSnapshotCollectorBot:"
    Write-Host "  Regime=On, Snapshot Output Dir=$SnapshotDir"
    Write-Host "  Coin List e.g. BTC,ETH,SOL,...  Scan Interval=15"
    Write-Host "  Collect 7-14 days, then re-run this script."
    Write-Host "See: project\OsEngine\Robots\CustomBots\RUNBOOK_PumpDumpLeading_Wire.md"
    exit 3
}

$argList = @(
    "run", "--project", $cliProj, "-c", "Release", "--",
    "--dir", $SnapshotDir,
    "--days", "$LookbackDays",
    "--horizon", "$HorizonMinutes",
    "--min-move", ($MinMovePct.ToString([System.Globalization.CultureInfo]::InvariantCulture))
)
if ($Sweep) {
    $argList += "--sweep"
}

Write-Host "dotnet $($argList -join ' ')"
& dotnet @argList
exit $LASTEXITCODE
