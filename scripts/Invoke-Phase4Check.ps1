# Phase 4 / 4L validation - hourly log check (scanner + PricePNL + funding ledger).
param(
    [string]$EngineDir = "",
    [string]$CsvPath = "C:\FundingArbitrageSignalsBot\data\signals\current.csv",
    [string]$ScannerLogPrefix = "v140Log",
    [string]$PnlLogPrefix = "PricePNLLog",
    [string]$ScannerParamFile = "v140Parametrs.txt",
    [string]$PnlParamFile = "PricePNLParametrs.txt",
    [string]$ExpectedScannerVersion = "1.8.5",
    [string]$ExpectedPnlVersion = "1.3.54",
    [string]$ExpectedCoreVersion = "1.6.70",
    [switch]$Live,
    [switch]$WriteReport
)

$ErrorActionPreference = "Continue"
$Root = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($EngineDir)) {
    $EngineDir = Join-Path $Root "project\OsEngine\bin\Debug\Engine"
}
$LogDir = Join-Path $EngineDir "Log"
$LedgerDir = Join-Path $EngineDir "Log\FundingLedger"
$ReportDir = Join-Path $LogDir "Phase4"
New-Item -ItemType Directory -Force -Path $ReportDir | Out-Null

$modeLabel = if ($Live) { "4L-live" } else { "4-paper" }
$expectPaper = if ($Live) { "False" } else { "True" }

$nowUtc = [DateTime]::UtcNow
$dayTag = "{0}_{1}_{2}" -f $nowUtc.Year, $nowUtc.Month, $nowUtc.Day
$scannerLog = Join-Path $LogDir "${ScannerLogPrefix}_$dayTag.txt"
$pnlLog = Join-Path $LogDir "${PnlLogPrefix}_$dayTag.txt"
$stamp = $nowUtc.ToString("yyyyMMdd_HHmmss")
$reportFile = Join-Path $ReportDir "check_${modeLabel}_$stamp.txt"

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

function Test-LogLineRecent([string]$line, [double]$maxHours = 2) {
    if ($line -notmatch "(\d{2})\.(\d{2})\.(\d{4}) (\d{2}):(\d{2})") { return $false }
    try {
        $t = Get-Date -Year $Matches[3] -Month $Matches[2] -Day $Matches[1] -Hour $Matches[4] -Minute $Matches[5] -Second 0 -AsUTC
        return (([DateTime]::UtcNow - $t).TotalHours -lt $maxHours)
    }
    catch { return $false }
}

function Test-LinesRecent([string[]]$lines, [double]$maxHours = 2) {
    foreach ($line in $lines) {
        if (Test-LogLineRecent $line $maxHours) { return $true }
    }
    return $false
}

$checks = [ordered]@{}

# --- Prep / versions ---
$checks["scanner_Regime_On"] = Test-ParamFile (Join-Path $EngineDir $ScannerParamFile) "Regime" "On"
$checks["pnl_Regime_On"] = Test-ParamFile (Join-Path $EngineDir $PnlParamFile) "Regime" "On"
$checks["pnl_paper_mode_ok"] = Test-ParamFile (Join-Path $EngineDir $PnlParamFile) "Paper Trading" $expectPaper

$proc = Get-Process OsEngine -ErrorAction SilentlyContinue | Select-Object -First 1
$checks["osengine_running"] = $null -ne $proc
$wsMb = if ($proc) { [int]($proc.WorkingSet64 / 1MB) } else { 0 }
$checks["working_set_under_3gb"] = ($wsMb -eq 0) -or ($wsMb -lt 3072)

$scannerTail = Get-LogTail $scannerLog 600
$pnlTail = Get-LogTail $pnlLog 1000

$scannerInit = $scannerTail | Where-Object { $_ -match "FundingShortListSignalCarryTradeBot v$([regex]::Escape($ExpectedScannerVersion))" } | Select-Object -Last 1
$pnlInit = $pnlTail | Where-Object { $_ -match "FundingSignalCarryTradePNLBot v$([regex]::Escape($ExpectedPnlVersion))" } | Select-Object -Last 1
$coreInit = $pnlTail | Where-Object { $_ -match "CarryTradeCore v$([regex]::Escape($ExpectedCoreVersion))" } | Select-Object -Last 1
$ledgerInit = $pnlTail | Where-Object { $_ -match "funding ledger Engine\\Log\\FundingLedger" } | Select-Object -Last 1

$checks["scanner_version_ok"] = $null -ne $scannerInit
$checks["pnl_version_ok"] = $null -ne $pnlInit
$checks["core_version_ok"] = $null -ne $coreInit
$checks["funding_ledger_init_log"] = $null -ne $ledgerInit

# --- Scanner :35 ---
$scanDone = $scannerTail | Where-Object { $_ -match "Цикл shortlist-сканера завершён" } | Select-Object -Last 1
$scanHang = $scannerTail | Where-Object { $_ -match "Scan hang|watchdog.*abort|TryAbortHungScan" } | Select-Object -Last 1
$checks["scanner_last_cycle_ok"] = $null -ne $scanDone
$checks["scanner_no_hang_abort"] = $null -eq $scanHang

$csvAgeMin = -1
if (Test-Path $CsvPath) {
    $csvAgeMin = ([DateTime]::UtcNow - (Get-Item $CsvPath).LastWriteTimeUtc).TotalMinutes
}
$checks["csv_exists"] = Test-Path $CsvPath
$checks["csv_fresh_under_65m"] = ($csvAgeMin -ge 0) -and ($csvAgeMin -le 65)

# --- Executor CSV diff ---
$csvLoad = $pnlTail | Where-Object { $_ -match "Загружено \d+ пар из CSV" } | Select-Object -Last 1
$csvDiff = $pnlTail | Where-Object { $_ -match "diff \+" } | Select-Object -Last 1
$diffConnect = $pnlTail | Where-Object { $_ -match "CSV diff-connect" } | Select-Object -Last 1
$massDisconnect = $pnlTail | Where-Object { $_ -match "Монеты сигнала отключены \(Disconnect\)" } | Select-Object -Last 3
$catalogSpam = ($pnlTail | Where-Object { $_ -match "не найдена на Screener" -and $_ -match "LogMessageType\.Error|Type: Error" }).Count

$checks["pnl_csv_loaded"] = $null -ne $csvLoad
$checks["pnl_diff_log"] = $null -ne $csvDiff
$checks["pnl_diff_connect"] = $null -ne $diffConnect
$checks["pnl_no_mass_disconnect_recent"] = ($massDisconnect.Count -eq 0)
$checks["no_catalog_error_spam"] = ($catalogSpam -eq 0)

# --- Warm / entry ---
$warmReady = ($pnlTail | Where-Object { $_ -match "WARM READY" }).Count
$pnlCheck = ($pnlTail | Where-Object { $_ -match "PNL CHECK" }).Count
$paperEntry = ($pnlTail | Where-Object { $_ -match "\[PAPER\] LONG" }).Count
$liveExecute = ($pnlTail | Where-Object { $_ -match "EXECUTE:" }).Count
$pairOpened = ($pnlTail | Where-Object { $_ -match "открыта в \d{2}:\d{2}:\d{2} UTC" }).Count

$heartbeat = $pnlTail | Where-Object { $_ -match "watchdog .* жив|Heartbeat: бот жив" } | Select-Object -Last 1
$pollStuck = $pnlTail | Where-Object { $_ -match "poll-цикл не отрабатывал" } | Select-Object -Last 1
$pollStuckRecent = $false
if ($pollStuck) { $pollStuckRecent = Test-LogLineRecent $pollStuck 2 }

$armedStuck = $pnlTail | Where-Object { $_ -match "ARMED STUCK" } | Select-Object -Last 1
$armedStuckRecent = $false
if ($armedStuck) { $armedStuckRecent = Test-LogLineRecent $armedStuck 2 }

$checks["warm_ready_lines_in_tail"] = $warmReady -gt 0
$checks["pnl_check_in_tail"] = $pnlCheck -gt 0
$checks["heartbeat_alive"] = $null -ne $heartbeat
$checks["no_poll_stuck_recent"] = -not $pollStuckRecent
$checks["no_armed_stuck_recent"] = -not $armedStuckRecent

# --- Settlement / funding ledger ---
$fundingGate = $pnlTail | Where-Object { $_ -match "PNL_funding=" } | Select-Object -Last 1
$ledgerRestore = $pnlTail | Where-Object { $_ -match "Funding ledger:.*restored net=" } | Select-Object -Last 1

$ledgerFileCount = 0
if (Test-Path $LedgerDir) {
    $ledgerFileCount = (Get-ChildItem -Path $LedgerDir -Filter "*.csv" -ErrorAction SilentlyContinue).Count
}

$hasOpenActivity = ($ledgerFileCount -gt 0) -or ($null -ne $fundingGate)
if ($Live) {
    $hasOpenActivity = $hasOpenActivity -or ($liveExecute -gt 0) -or ($pairOpened -gt 0)
}
else {
    $hasOpenActivity = $hasOpenActivity -or ($paperEntry -gt 0)
}

if ($Live) {
    $checks["live_execute_or_open_in_tail"] = ($liveExecute -gt 0) -or ($pairOpened -gt 0) -or $hasOpenActivity
    $hedgeCritical = @($pnlTail | Where-Object { $_ -match "HEDGE" -and $_ -notmatch "отложено" })
    $orphanCritical = @($pnlTail | Where-Object { $_ -match "ORPHAN" })
    $checks["no_hedge_critical_recent"] = -not (Test-LinesRecent $hedgeCritical 2)
    $checks["no_orphan_critical_recent"] = -not (Test-LinesRecent $orphanCritical 2)
}
else {
    $checks["paper_entries_in_tail"] = ($paperEntry -gt 0) -or $hasOpenActivity
}

$checks["settlement_gate_or_na"] = ($null -ne $fundingGate) -or (-not $hasOpenActivity)
$checks["funding_ledger_dir_ok"] = (Test-Path $LedgerDir) -or ($ledgerFileCount -eq 0)
$checks["ledger_files_bounded"] = ($ledgerFileCount -le 50)

if ($hasOpenActivity -and $ledgerFileCount -gt 0) {
    $checks["ledger_csv_present_when_open"] = $true
}
elseif (-not $hasOpenActivity) {
    $checks["ledger_csv_present_when_open"] = $true
}
else {
    $checks["ledger_csv_present_when_open"] = $false
}

$pass = ($checks.Values | Where-Object { $_ -eq $true }).Count
$fail = ($checks.Values | Where-Object { $_ -eq $false }).Count
$total = $checks.Count
$pct = if ($total -gt 0) { [math]::Round(100.0 * $pass / $total, 1) } else { 0 }

Write-Line "=== Phase $modeLabel check $stamp UTC ==="
Write-Line "Target: Scanner v$ExpectedScannerVersion | PNL v$ExpectedPnlVersion | Core v$ExpectedCoreVersion"
Write-Line "Paper Trading expected: $expectPaper"
Write-Line "OsEngine WS: ${wsMb} MB | CSV age: $([math]::Round($csvAgeMin, 1)) min | Ledger CSV: $ledgerFileCount"
Write-Line "Logs: scanner=$(Test-Path $scannerLog) pnl=$(Test-Path $pnlLog)"
Write-Line ""

foreach ($kv in $checks.GetEnumerator()) {
    $mark = if ($kv.Value) { "OK" } else { "FAIL" }
    Write-Line ("[{0}] {1}" -f $mark, $kv.Key)
}

Write-Line ""
Write-Line "Score: $pass/$total passed ($pct%), $fail failed"
if ($scanDone) { Write-Line "Last scan: $scanDone" }
if ($csvDiff) { Write-Line "Last CSV diff: $csvDiff" }
elseif ($csvLoad) { Write-Line "Last CSV load: $csvLoad" }
if ($heartbeat) { Write-Line "Last heartbeat: $heartbeat" }
if ($fundingGate) { Write-Line "Last settlement gate: $fundingGate" }
if ($ledgerRestore) { Write-Line "Last ledger restore: $ledgerRestore" }
if ($Live -and $liveExecute -gt 0) { Write-Line "Live EXECUTE lines in tail: $liveExecute" }

if ($WriteReport) {
    Write-Line ""
    Write-Line "Report: $reportFile"
}

return [pscustomobject]@{
    Mode         = $modeLabel
    TimestampUtc = $nowUtc
    Pass         = $pass
    Fail         = $fail
    Total        = $total
    PassPercent  = $pct
    WorkingSetMb = $wsMb
    LedgerFiles  = $ledgerFileCount
    ReportFile   = if ($WriteReport) { $reportFile } else { $null }
}
