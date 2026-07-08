# Phase 4 paper validation - hourly log check for v140 + PricePNL.
param(
    [string]$EngineDir = "",
    [string]$CsvPath = "C:\FundingArbitrageSignalsBot\data\signals\current.csv",
    [switch]$WriteReport
)

$ErrorActionPreference = "Continue"
$Root = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($EngineDir)) {
    $EngineDir = Join-Path $Root "project\OsEngine\bin\Debug\Engine"
}
$LogDir = Join-Path $EngineDir "Log"
$ReportDir = Join-Path $LogDir "Phase4"
New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null

$nowUtc = [DateTime]::UtcNow
$dayTag = "{0}_{1}_{2}" -f $nowUtc.Year, $nowUtc.Month, $nowUtc.Day
$v140Log = Join-Path $LogDir "v140Log_$dayTag.txt"
$pnlLog = Join-Path $LogDir "PricePNLLog_$dayTag.txt"
$stamp = $nowUtc.ToString("yyyyMMdd_HHmmss")
$reportFile = Join-Path $ReportDir "check_$stamp.txt"

function Write-Line([string]$msg) {
    Write-Host $msg
    if ($WriteReport) { Add-Content -Path $reportFile -Value $msg -Encoding UTF8 }
}

function Get-LogTail([string]$path, [int]$lines = 400) {
    if (-not (Test-Path $path)) { return @() }
    return Get-Content -Path $path -Tail $lines -ErrorAction SilentlyContinue
}

function Test-ParamFile([string]$path, [string]$name, [string]$expected) {
    if (-not (Test-Path $path)) { return $false }
    $line = Get-Content $path | Where-Object { $_ -like "$name#*" } | Select-Object -First 1
    if (-not $line) { return $false }
    $parts = $line -split '#'
    if ($parts.Count -lt 2) { return $false }
    $current = if ($parts.Count -ge 4 -and -not [string]::IsNullOrWhiteSpace($parts[3])) { $parts[3] } else { $parts[1] }
    return $current -eq $expected
}

$checks = [ordered]@{}

# --- Prep ---
$checks["v140_Regime_On"] = Test-ParamFile (Join-Path $EngineDir "v140Parametrs.txt") "Regime" "On"
$checks["pnl_Regime_On"] = Test-ParamFile (Join-Path $EngineDir "PricePNLParametrs.txt") "Regime" "On"
$checks["pnl_Paper_True"] = Test-ParamFile (Join-Path $EngineDir "PricePNLParametrs.txt") "Paper Trading" "True"
$checks["pnl_Debug_True"] = Test-ParamFile (Join-Path $EngineDir "PricePNLParametrs.txt") "Enable Debug Logs" "True"

$proc = Get-Process OsEngine -ErrorAction SilentlyContinue | Select-Object -First 1
$checks["osengine_running"] = $null -ne $proc
$wsMb = if ($proc) { [int]($proc.WorkingSet64 / 1MB) } else { 0 }

$v140Tail = Get-LogTail $v140Log 600
$pnlTail = Get-LogTail $pnlLog 800

# --- Scanner :35 ---
$scanDone = $v140Tail | Where-Object { $_ -match "Цикл shortlist-сканера завершён" } | Select-Object -Last 1
$scanHang = $v140Tail | Where-Object { $_ -match "Scan hang|watchdog.*abort|TryAbortHungScan" } | Select-Object -Last 1
$checks["scanner_last_cycle_ok"] = $null -ne $scanDone
$checks["scanner_no_hang_abort"] = $null -eq $scanHang

$csvAgeMin = -1
if (Test-Path $CsvPath) {
    $csvAgeMin = ([DateTime]::UtcNow - (Get-Item $CsvPath).LastWriteTimeUtc).TotalMinutes
}
$checks["csv_exists"] = Test-Path $CsvPath
$checks["csv_fresh_under_65m"] = ($csvAgeMin -ge 0) -and ($csvAgeMin -le 65)

# --- Executor CSV diff (v1.6.17+) ---
$csvLoad = $pnlTail | Where-Object { $_ -match "Загружено \d+ пар из CSV" } | Select-Object -Last 1
$csvDiff = $pnlTail | Where-Object { $_ -match "diff \+" } | Select-Object -Last 1
$diffConnect = $pnlTail | Where-Object { $_ -match "CSV diff-connect" } | Select-Object -Last 1
$massDisconnect = $pnlTail | Where-Object { $_ -match "Монеты сигнала отключены \(Disconnect\)" } | Select-Object -Last 3

$checks["pnl_csv_loaded"] = $null -ne $csvLoad
$checks["pnl_diff_log"] = $null -ne $csvDiff
$checks["pnl_diff_connect"] = $null -ne $diffConnect
$checks["pnl_no_mass_disconnect_recent"] = ($massDisconnect.Count -eq 0)

# --- Warm / entry ---
$warmReady = ($pnlTail | Where-Object { $_ -match "WARM READY" }).Count
$pnlCheck = ($pnlTail | Where-Object { $_ -match "PNL CHECK" }).Count
$paperEntry = ($pnlTail | Where-Object { $_ -match "\[PAPER\] LONG" }).Count
$watchdog = $pnlTail | Where-Object { $_ -match "watchdog .* жив" } | Select-Object -Last 1
$armedStuck = $pnlTail | Where-Object { $_ -match "ARMED STUCK" } | Select-Object -Last 1
$armedStuckRecent = $false
if ($armedStuck -match "(\d{2})\.(\d{2})\.(\d{4}) (\d{2}):(\d{2})") {
    try {
        $stuckUtc = Get-Date -Year $Matches[3] -Month $Matches[2] -Day $Matches[1] -Hour $Matches[4] -Minute $Matches[5] -Second 0 -AsUTC
        $armedStuckRecent = (([DateTime]::UtcNow - $stuckUtc).TotalHours -lt 2)
    }
    catch { $armedStuckRecent = $true }
}

$checks["warm_ready_lines_in_tail"] = $warmReady -gt 0
$checks["pnl_check_in_tail"] = $pnlCheck -gt 0
$checks["paper_entries_in_tail"] = $paperEntry -gt 0
$checks["watchdog_alive"] = $null -ne $watchdog
$checks["no_armed_stuck_recent"] = -not $armedStuckRecent

# --- Version init ---
$pnlInit = $pnlTail | Where-Object { $_ -match "FundingSignalCarryTradePNLBot v1\.3\.2" } | Select-Object -Last 1
$checks["pnl_v132_started"] = $null -ne $pnlInit

$pass = ($checks.Values | Where-Object { $_ -eq $true }).Count
$fail = ($checks.Values | Where-Object { $_ -eq $false }).Count
$total = $checks.Count

Write-Line "=== Phase 4 check $stamp UTC ==="
Write-Line "OsEngine WS: ${wsMb} MB | CSV age: $([math]::Round($csvAgeMin, 1)) min"
Write-Line "Logs: v140=$(Test-Path $v140Log) pnl=$(Test-Path $pnlLog)"
Write-Line ""

foreach ($kv in $checks.GetEnumerator()) {
    $mark = if ($kv.Value) { "OK" } else { "FAIL" }
    Write-Line ("[{0}] {1}" -f $mark, $kv.Key)
}

Write-Line ""
Write-Line "Score: $pass/$total passed, $fail failed"
if ($scanDone) { Write-Line "Last scan: $scanDone" }
if ($csvDiff) { Write-Line "Last CSV diff: $csvDiff" }
if ($csvLoad -and -not $csvDiff) { Write-Line "Last CSV load: $csvLoad" }
if ($watchdog) { Write-Line "Last watchdog: $watchdog" }

if ($WriteReport) {
    Write-Line ""
    Write-Line "Report: $reportFile"
}

return [pscustomobject]@{
    TimestampUtc = $nowUtc
    Pass         = $pass
    Fail         = $fail
    Total        = $total
    WorkingSetMb = $wsMb
    ReportFile   = if ($WriteReport) { $reportFile } else { $null }
}
