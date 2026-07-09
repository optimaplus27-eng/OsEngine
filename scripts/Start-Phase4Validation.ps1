# Start Phase 4 (24h paper) or Phase 4L (live) - baseline + OsEngine + first check.
param(
    [switch]$SkipLaunch,
    [switch]$Live,
    [int]$CheckIntervalMinutes = 60
)

$ErrorActionPreference = "Stop"
$Root = Split-Path $PSScriptRoot -Parent
$Exe = Join-Path $Root "project\OsEngine\bin\Debug\OsEngine.exe"
$ReportDir = Join-Path $Root "project\OsEngine\bin\Debug\Engine\Log\Phase4"
New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null

$startUtc = [DateTime]::UtcNow
$endUtc = $startUtc.AddHours(24)
$manifest = Join-Path $ReportDir "phase4_manifest.txt"
$phaseName = if ($Live) { "Phase 4L live validation" } else { "Phase 4 paper validation" }
$checklist = if ($Live) { "README (Фаза 4L)" } else { "README (Фаза 4)" }

@"
$phaseName START
Mode:        $(if ($Live) { 'Live' } else { 'Paper' })
Started UTC: $($startUtc.ToString('yyyy-MM-dd HH:mm:ss'))
Ends UTC:    $($endUtc.ToString('yyyy-MM-dd HH:mm:ss'))
Scanner:     FundingShortListSignalCarryTradeBot v1.8.5
Executor:    FundingSignalCarryTradePNLBot v1.3.56 (CarryTradeCore v1.6.72)
Funding:     model ledger Engine/Log/FundingLedger (v1.3.56)
Success:     >=20/24 hourly checks @ >=85% score; zero critical incidents
Checklist:   project/OsEngine/Robots/CustomBots/README_FundingCarryTradeBots.md $checklist
"@ | Set-Content -Path $manifest -Encoding UTF8

if (-not $SkipLaunch) {
    if (-not (Test-Path $Exe)) {
        throw "Build first: dotnet build project/OsEngine/OsEngine.csproj -c Debug"
    }
    $p = Get-Process OsEngine -ErrorAction SilentlyContinue
    if (-not $p) {
        Write-Host "Starting OsEngine..."
        Start-Process -FilePath $Exe -WorkingDirectory (Split-Path $Exe -Parent)
        Start-Sleep -Seconds 15
    }
    else {
        Write-Host "OsEngine already running PID=$($p.Id)"
    }
}

$checkArgs = @{ WriteReport = $true }
if ($Live) { $checkArgs["Live"] = $true }
& (Join-Path $PSScriptRoot "Invoke-Phase4Check.ps1") @checkArgs | Out-Null

$ws = Get-Process OsEngine -ErrorAction SilentlyContinue | Select-Object -First 1
if ($ws) {
    $baseline = "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss UTC')] Baseline WorkingSet $([int]($ws.WorkingSet64/1MB)) MB PID=$($ws.Id)"
    Add-Content -Path $manifest -Value $baseline -Encoding UTF8
    Write-Host $baseline
}

Write-Host ""
Write-Host "$phaseName started. Manifest: $manifest"
$monitorArgs = if ($Live) { " -Live" } else { "" }
Write-Host "Hourly:  .\Run-Phase4HourlyMonitor.ps1$monitorArgs"
Write-Host "Manual:  .\Invoke-Phase4Check.ps1$monitorArgs -WriteReport"
Write-Host "Final:   .\Invoke-Phase4FinalSummary.ps1 (after 24h)"
Write-Host "Ends: $($endUtc.ToString('HH:mm:ss')) UTC on $($endUtc.ToString('yyyy-MM-dd'))"
