# Quick Smart Money Phase 4 health check (CSV + log tail)
param(
    [int]$CsvMaxAgeMinutes = 20,
    [int]$LogTailLines = 2000
)

$ErrorActionPreference = "Continue"
$CsvPath = "C:\FundingArbitrageSignalsBot\data\signals\smart_money_signals.csv"
$LogDir = Join-Path (Split-Path $PSScriptRoot -Parent) "project\OsEngine\bin\Debug\Engine\Log"
$now = [DateTime]::UtcNow
$score = 0
$max = 0
$issues = [System.Collections.Generic.List[string]]::new()

function Test-Check([bool]$ok, [string]$name) {
    script:max++
    if ($ok) { script:score++ ; Write-Host "[OK] $name" -ForegroundColor Green }
    else { Write-Host "[!!] $name" -ForegroundColor Yellow; $issues.Add($name) }
}

Write-Host "Smart Money Phase 4 check @ $($now.ToString('yyyy-MM-dd HH:mm:ss')) UTC" -ForegroundColor Cyan

$TestExe = Join-Path (Split-Path $PSScriptRoot -Parent) "project\OsEngine\bin\Debug\OsEngine.exe"

$p = & (Join-Path $PSScriptRoot "Get-TestOsEngineProcess.ps1")
Test-Check ($null -ne $p) "TEST OsEngine running$(if ($p) { " PID=$($p.Id)" }) ($TestExe)"

Test-Check (Test-Path $CsvPath) "CSV exists: $CsvPath"
if (Test-Path $CsvPath) {
    $csv = Get-Item $CsvPath
    $ageMin = ($now - $csv.LastWriteTimeUtc).TotalMinutes
    Test-Check ($ageMin -le $CsvMaxAgeMinutes) "CSV fresh (${ageMin:N0} min old, max $CsvMaxAgeMinutes)"
    $lines = @(Get-Content $CsvPath -ErrorAction SilentlyContinue | Where-Object { $_ -and $_ -notmatch '^symbol,' })
    Test-Check ($lines.Count -gt 0) "CSV has $($lines.Count) signal row(s)"
    $binance = $lines | Where-Object { $_ -match ',binance,' }
    Test-Check ($binance.Count -gt 0) "CSV has binance signals ($($binance.Count))"
}

$logFiles = @()
if (Test-Path $LogDir) {
    $logFiles = Get-ChildItem $LogDir -Filter "*.txt" -Recurse -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 5
}

$patterns = @(
    @{ Name = "Scanner init v1.3"; Pattern = "SmartMoneyDivergenceScannerBot v1\.3" },
    @{ Name = "Executor init v1.5.3"; Pattern = "SmartMoneyDivergenceExecutorBot v1\.5\.3" },
    @{ Name = "CSV export"; Pattern = "SmartMoney CSV" },
    @{ Name = "CSV import"; Pattern = "📥 SmartMoney CSV" },
    @{ Name = "Confirm 2/2"; Pattern = "SmartMoney confirm 2/2" },
    @{ Name = "Paper entry"; Pattern = "\[PAPER\] (LONG|SHORT)" },
    @{ Name = "Paper close"; Pattern = "\[PAPER\] CLOSED" }
)

$tail = ""
if ($logFiles.Count -gt 0) {
    $tail = Get-Content $logFiles[0].FullName -Tail $LogTailLines -ErrorAction SilentlyContinue -Raw
    foreach ($pat in $patterns) {
        Test-Check ($tail -match $pat.Pattern) $pat.Name
    }
}
else {
    Test-Check $false "Log files found under $LogDir"
}

Write-Host ""
Write-Host "Score: $score / $max"
if ($issues.Count -gt 0) {
    Write-Host "Open items:" -ForegroundColor Yellow
    $issues | ForEach-Object { Write-Host "  - $_" }
}
