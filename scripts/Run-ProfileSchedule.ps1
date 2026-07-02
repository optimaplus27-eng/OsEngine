# Waits for UTC windows and runs Profile-OsEngine.ps1 for scenarios A/B/C.
param(
    [int]$PidOverride = 0
)

$ErrorActionPreference = "Continue"
$Root = Split-Path $PSScriptRoot -Parent
$ProfileScript = Join-Path $PSScriptRoot "Profile-OsEngine.ps1"
$OutDir = Join-Path $Root "project\OsEngine\bin\Debug\Engine\Log\Profile"
$LogFile = Join-Path $OutDir "schedule_$(Get-Date -Format 'yyyyMMdd_HHmmss').log"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

function Write-Log([string]$msg) {
    $line = "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss UTC')] $msg"
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
    Write-Host $line
}

function Get-OsEnginePid {
    if ($PidOverride -gt 0) { return $PidOverride }
    $p = Get-Process -Name OsEngine -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($p) { return $p.Id }
    return 0
}

function Wait-UntilUtc([datetime]$targetUtc) {
    while ([datetime]::UtcNow -lt $targetUtc) {
        $left = ($targetUtc - [datetime]::UtcNow).TotalSeconds
        if ($left -gt 60) { Start-Sleep -Seconds 30 }
        elseif ($left -gt 5) { Start-Sleep -Seconds 5 }
        else { Start-Sleep -Milliseconds 500 }
    }
}

function Invoke-Scenario([string]$scenario, [int]$durationSec, [int]$enginePid) {
    Write-Log "START scenario $scenario PID=$enginePid duration=${durationSec}s"
    try {
        & $ProfileScript -Scenario $scenario -DurationSec $durationSec -ProcessId $enginePid
        Write-Log "DONE scenario $scenario"
    }
    catch {
        Write-Log "FAIL scenario $scenario : $_"
    }
}

function Test-ArmedPosition {
    $pnlLog = Join-Path $Root "project\OsEngine\bin\Debug\Engine\Log\PricePNLLog_$(Get-Date -Format 'yyyy_M_d').txt"
    if (-not (Test-Path $pnlLog)) { return $false }
    $tail = Get-Content -Path $pnlLog -Tail 200 -ErrorAction SilentlyContinue
    return ($tail -match 'ARMED|PositionsOpen') -ne $null
}

$enginePid = Get-OsEnginePid
if ($enginePid -le 0) {
    Write-Log "ERROR: OsEngine not running"
    exit 1
}

Write-Log "Scheduler started. OsEngine PID=$enginePid"
Write-Log "Log: $LogFile"

$now = [datetime]::UtcNow
$hour = $now.Hour

# A: :34:45 - :36:45 UTC (CoinGlass scan at :35)
$aStart = [datetime]::SpecifyKind(
    (Get-Date -Year $now.Year -Month $now.Month -Day $now.Day -Hour $hour -Minute 34 -Second 45),
    [DateTimeKind]::Utc)
if ($aStart -le $now) {
    $aStart = $aStart.AddHours(1)
}
Write-Log "Scenario A scheduled at $($aStart.ToString('HH:mm:ss')) UTC"
Wait-UntilUtc $aStart
$enginePid = Get-OsEnginePid
if ($enginePid -le 0) { Write-Log "ERROR: OsEngine died before A"; exit 1 }
Invoke-Scenario "A" 120 $enginePid

# B: :53:45 - :56:45 UTC (entry window :54-:56)
$bStart = [datetime]::SpecifyKind(
    (Get-Date -Year $aStart.Year -Month $aStart.Month -Day $aStart.Day -Hour $aStart.Hour -Minute 53 -Second 45),
    [DateTimeKind]::Utc)
if ($bStart -le [datetime]::UtcNow) {
    $bStart = $bStart.AddHours(1)
}
Write-Log "Scenario B scheduled at $($bStart.ToString('HH:mm:ss')) UTC"
Wait-UntilUtc $bStart
$enginePid = Get-OsEnginePid
if ($enginePid -le 0) { Write-Log "ERROR: OsEngine died before B"; exit 1 }
Invoke-Scenario "B" 180 $enginePid

# C: armed position - run after B if position detected, else skip
Start-Sleep -Seconds 30
if (Test-ArmedPosition) {
    $enginePid = Get-OsEnginePid
    if ($enginePid -gt 0) {
        Write-Log "Armed position detected - scenario C"
        Invoke-Scenario "C" 120 $enginePid
    }
}
else {
    Write-Log "SKIP scenario C - no ARMED/PositionsOpen in recent PricePNL log"
}

Write-Log "Scheduler finished"
