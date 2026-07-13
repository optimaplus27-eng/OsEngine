# Smart Money Divergence — Phase 4 paper preflight (24h)
# Repo: OsEngine-master — TEST
param(
    [switch]$SkipBuild,
    [switch]$SkipLaunch,
    [switch]$UseExchangeCatalog
)

$ErrorActionPreference = "Stop"
$Root = Split-Path $PSScriptRoot -Parent
$Exe = Join-Path $Root "project\OsEngine\bin\Debug\OsEngine.exe"
$SignalsDir = "C:\FundingArbitrageSignalsBot\data\signals"
$SnapshotsDir = "C:\FundingArbitrageSignalsBot\data\snapshots"
$CsvPath = Join-Path $SignalsDir "smart_money_signals.csv"
$ReportDir = Join-Path (Split-Path $Exe -Parent) "Engine\Log\Phase4"
New-Item -ItemType Directory -Force -Path $SignalsDir, $SnapshotsDir, $ReportDir | Out-Null

$startUtc = [DateTime]::UtcNow
$endUtc = $startUtc.AddHours(24)
$manifest = Join-Path $ReportDir "smart_money_phase4_manifest.txt"

if (-not $SkipBuild) {
    Write-Host "Stopping OsEngine (if running)..."
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ((Get-Process OsEngine -ErrorAction SilentlyContinue) -and ([DateTime]::UtcNow -lt $deadline)) {
        cmd /c "taskkill /F /IM OsEngine.exe >nul 2>&1"
        Start-Sleep -Seconds 2
    }
    if (Get-Process OsEngine -ErrorAction SilentlyContinue) {
        throw "OsEngine still running - close it manually before rebuild"
    }
    Start-Sleep -Seconds 1
    Write-Host "Building OsEngine (Debug)..."
    Push-Location (Join-Path $Root "project")
    dotnet build OsEngine\OsEngine.csproj -c Debug
    if ($LASTEXITCODE -ne 0) { throw "Build failed" }
    dotnet test OsEngine.Tests\OsEngine.Tests.csproj -c Debug --filter "FullyQualifiedName~SmartMoney" --no-build
    if ($LASTEXITCODE -ne 0) { throw "SmartMoney tests failed" }
    Pop-Location
}

$coinSource = if ($UseExchangeCatalog) { "Exchange Catalog (default v1.3.0)" } else { "Manual: BTC,ETH,SOL,BNB,XRP,DOGE,AVAX,LINK" }

@"
Smart Money Phase 4 paper START
Versions:    Scanner 1.3.0 / Executor 1.5.3
Started UTC: $($startUtc.ToString('yyyy-MM-dd HH:mm:ss'))
Ends UTC:    $($endUtc.ToString('yyyy-MM-dd HH:mm:ss'))
Variant:     A - scanner 4 exchanges REST + executor binance
Coin Source: $coinSource
CSV:         $CsvPath
Runbook:     project\OsEngine\Robots\CustomBots\RUNBOOK_SmartMoneyDivergence_Phase4.md
Session log: project\OsEngine\Robots\CustomBots\PHASE4_SESSION.md
"@ | Set-Content -Path $manifest -Encoding UTF8

if (-not $SkipLaunch) {
    if (-not (Test-Path $Exe)) { throw "Missing $Exe - build first" }
    $p = Get-Process OsEngine -ErrorAction SilentlyContinue
    if (-not $p) {
        Write-Host "Starting OsEngine from TEST build..."
        Start-Process -FilePath $Exe -WorkingDirectory (Split-Path $Exe -Parent)
        Start-Sleep -Seconds 12
    }
    else {
        Write-Host "OsEngine already running PID=$($p.Id)"
    }
}

Write-Host ""
Write-Host "=== Smart Money Phase 4 - create bots in OsEngine UI ===" -ForegroundColor Cyan
Write-Host ""
Write-Host "1. SCANNER: SmartMoneyDivergenceScannerBot"
Write-Host "   Name: SM-Scanner-Phase4"
Write-Host "   Regime: On"
Write-Host "   Exchange Count: 4 | Scan Interval: 15 min"
Write-Host "   Signals Output: $CsvPath"
if ($UseExchangeCatalog) {
    Write-Host "   Coin Source: Exchange Catalog (defaults OK)"
}
else {
    Write-Host "   Coin Source: Manual | Coin List: BTC,ETH,SOL,BNB,XRP,DOGE,AVAX,LINK"
}
Write-Host "   Exchange Id 1-4: binance, bybit, okx, bitget"
Write-Host ""
Write-Host "2. EXECUTOR: SmartMoneyDivergenceExecutorBot"
Write-Host "   Name: SM-Executor-Binance-Phase4"
Write-Host "   Regime: On | Paper Trading: true"
Write-Host "   Signals Path: $CsvPath"
Write-Host "   Exchange Count: 1 | Exchange Id 1: binance | Symbol Example Ex 1: BTCUSDT"
Write-Host "   Max Open Positions: 4 | Confirm Cycles: 2"
Write-Host "   Volume type: Contracts | Volume: 1"
Write-Host "   Screener tabs (Binance Futures): BTC,ETH,SOL,BNB,XRP,DOGE,AVAX,LINK perps - Connect, bid/ask > 0"
Write-Host ""
Write-Host "3. ORDER: Scanner On -> wait first CSV (<=15 min) -> Executor Connect -> Regime On"
Write-Host ""
Write-Host "Manifest: $manifest"
Write-Host "Ends: $($endUtc.ToString('HH:mm:ss')) UTC on $($endUtc.ToString('yyyy-MM-dd'))"
