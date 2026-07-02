# Profile-OsEngine.ps1 - CPU profile for OsEngine carry-trade (production: FundingSignalCarryTradePNLBot / PricePNL).
# Usage:
#   .\Profile-OsEngine.ps1 -Scenario B -DurationSec 180
#   .\Profile-OsEngine.ps1 -ProcessId 1234 -Scenario C -DurationSec 120
#
# Scenarios:
#   A - :35 UTC  CoinGlass + REST scan (v140 scanner) — общий для OsEngine
#   B - :54-:56  FundingSignalCarryTradePNLBot entry window (PricePNLLog, warm, PNL CHECK)
#   C - armed    открытая позиция PricePNL, post-settlement / ARMED close-check
#
# Requires: dotnet tool install -g dotnet-trace
# Output: .nettrace + report in project/OsEngine/bin/Debug/Engine/Log/Profile/

param(
    [ValidateSet("A", "B", "C")]
    [string]$Scenario = "B",
    [int]$DurationSec = 180,
    [int]$ProcessId = 0,
    [switch]$LaunchOsEngine
)

$ErrorActionPreference = "Stop"
$Root = Split-Path $PSScriptRoot -Parent
$Exe = Join-Path $Root "project\OsEngine\bin\Debug\OsEngine.exe"
$OutDir = Join-Path $Root "project\OsEngine\bin\Debug\Engine\Log\Profile"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$traceFile = Join-Path $OutDir "OsEngine_${Scenario}_${stamp}.nettrace"
$reportFile = Join-Path $OutDir "OsEngine_${Scenario}_${stamp}_report.txt"

function Get-OsEnginePid {
    $p = Get-Process -Name OsEngine -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($p) { return $p.Id }
    return 0
}

if ($LaunchOsEngine -and -not (Get-OsEnginePid)) {
    if (-not (Test-Path $Exe)) {
        throw "OsEngine.exe not found: $Exe. Build: dotnet build project/OsEngine/OsEngine.csproj -c Debug"
    }
    Write-Host "Starting OsEngine..."
    Start-Process -FilePath $Exe -WorkingDirectory (Split-Path $Exe -Parent)
    Start-Sleep -Seconds 15
}

if ($ProcessId -le 0) {
    $ProcessId = Get-OsEnginePid
}
if ($ProcessId -le 0) {
    throw "OsEngine is not running. Start manually or use -LaunchOsEngine"
}

Write-Host "Scenario $Scenario, PID=$ProcessId, duration ${DurationSec}s"
Write-Host "Trace: $traceFile"

$scenarioHint = switch ($Scenario) {
    "A" { "v140 scanner Regime=On, near :35 UTC (CoinGlass+REST)" }
    "B" { "FundingSignalCarryTradePNLBot Regime=On, near :54-:56 UTC (PricePNL entry window)" }
    "C" { "FundingSignalCarryTradePNLBot: open carry / ARMED position (PricePNLLog)" }
}
Write-Host "Hint: $scenarioHint"

$durationSpan = [TimeSpan]::FromSeconds($DurationSec)
$durationArg = $durationSpan.ToString("c")

dotnet-trace collect `
    --process-id $ProcessId `
    --duration $durationArg `
    --output $traceFile

Write-Host "Generating report..."
$reportHeader = @"
OsEngine CPU profile
Scenario: $Scenario
PID: $ProcessId
Duration: ${DurationSec}s
Started: $(Get-Date -Format o)
Trace: $traceFile
Hint: $scenarioHint

Open .nettrace in Visual Studio (Debug > Performance Profiler > Open) or https://www.speedscope.app

"@
Set-Content -Path $reportFile -Value $reportHeader -Encoding UTF8

try {
    dotnet-trace report $traceFile topN -n 25 2>&1 | Out-File -FilePath $reportFile -Append -Encoding UTF8
    "`n--- inclusive ---" | Out-File -FilePath $reportFile -Append -Encoding UTF8
    dotnet-trace report $traceFile topN -n 25 --inclusive 2>&1 | Out-File -FilePath $reportFile -Append -Encoding UTF8
}
catch {
    "dotnet-trace report failed - open .nettrace in Visual Studio Performance Profiler or speedscope.app" |
        Out-File -FilePath $reportFile -Append -Encoding UTF8
}

Write-Host "Done:"
Write-Host "  $traceFile"
Write-Host "  $reportFile"
