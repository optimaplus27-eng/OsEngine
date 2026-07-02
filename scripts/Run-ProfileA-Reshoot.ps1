# One-shot: scenario A at :35 UTC, 300s (CoinGlass + REST).
param(
    [int]$DurationSec = 300,
    [int]$ProcessId = 0,
    [int]$TargetHour = -1,
    [int]$TargetMinute = 35,
    [int]$TargetSecond = 0
)

$ErrorActionPreference = "Stop"
$Root = Split-Path $PSScriptRoot -Parent
$ProfileScript = Join-Path $PSScriptRoot "Profile-OsEngine.ps1"
$OutDir = Join-Path $Root "project\OsEngine\bin\Debug\Engine\Log\Profile"
$LogFile = Join-Path $OutDir "reshoot_A_$(Get-Date -Format 'yyyyMMdd_HHmmss').log"
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

function Write-Log([string]$msg) {
    $line = "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss UTC')] $msg"
    Add-Content -Path $LogFile -Value $line -Encoding UTF8
    Write-Host $line
}

function Get-OsEnginePid {
    if ($ProcessId -gt 0) { return $ProcessId }
    $p = Get-Process -Name OsEngine -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($p) { return $p.Id }
    return 0
}

$now = [datetime]::UtcNow
$hour = if ($TargetHour -ge 0) { $TargetHour } else { $now.Hour }
$target = [datetime]::SpecifyKind(
    (Get-Date -Year $now.Year -Month $now.Month -Day $now.Day -Hour $hour -Minute $TargetMinute -Second $TargetSecond),
    [DateTimeKind]::Utc)
if ($target -le $now) { $target = $target.AddHours(1) }

$enginePid = Get-OsEnginePid
if ($enginePid -le 0) {
    Write-Log "ERROR: OsEngine not running"
    exit 1
}

Write-Log "Reshoot A: wait until $($target.ToString('HH:mm:ss')) UTC, PID=$enginePid, duration=${DurationSec}s"
Write-Log "Log: $LogFile"

while ([datetime]::UtcNow -lt $target) {
    $left = ($target - [datetime]::UtcNow).TotalSeconds
    if ($left -gt 60) { Start-Sleep -Seconds 30 }
    elseif ($left -gt 5) { Start-Sleep -Seconds 5 }
    else { Start-Sleep -Milliseconds 500 }
}

$enginePid = Get-OsEnginePid
if ($enginePid -le 0) {
    Write-Log "ERROR: OsEngine died before trace"
    exit 1
}

Write-Log "START scenario A PID=$enginePid"
& $ProfileScript -Scenario A -DurationSec $DurationSec -ProcessId $enginePid
Write-Log "DONE scenario A reshoot"
