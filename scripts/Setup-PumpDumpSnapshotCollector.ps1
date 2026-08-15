# Wire PumpDumpSnapshotCollectorBot for 7-14 day hit-rate calibration.
param(
    [string]$BotName = "PD Snapshot",
    [switch]$KeepRegimeOff,
    [switch]$SkipRestart,
    [ValidateSet("Exchange Catalog", "Manual")]
    [string]$CoinSource = "Exchange Catalog"
)

$ErrorActionPreference = "Stop"
$Root = Split-Path $PSScriptRoot -Parent
$Engine = Join-Path $Root "project\OsEngine\bin\Debug\Engine"
$SnapshotDir = "C:\FundingArbitrageSignalsBot\data\snapshots\pump_dump"
$KeeperLine = "$BotName@PumpDumpSnapshotCollectorBot@False@"

if (-not $SkipRestart) {
    Write-Host "Stopping OsEngine..."
    & (Join-Path $PSScriptRoot "Stop-TestOsEngine.ps1")
}

New-Item -ItemType Directory -Force -Path $SnapshotDir | Out-Null

$regime = if ($KeepRegimeOff) { "Off" } else { "On" }
# Manual fallback list (also used when catalog_empty).
$coins = "BTC,ETH,SOL,XRP,DOGE,ADA,AVAX,LINK,DOT,NEAR"

# Param format matches OsEngine StrategyParameter.GetStringToSave / LoadParamFromString.
# Always write MaxExchanges Id slots so constructor CreateParameter names match.
$paramLines = @(
    "Exchange Count#4#4#1#8#1#Absolute#"
    "Regime#$regime#Off#On#"
    "Snapshot Output Dir#$SnapshotDir#$SnapshotDir#"
    "Scan Interval (min)#15#15#1#240#1#Absolute#"
    "Scan Phase Offset (min)#12#12#0#59#1#Absolute#"
    "Coin Source#$CoinSource#Exchange Catalog#Manual#"
    "Coin List (CSV)#$coins#$coins#"
    "Catalog Min Exchanges#2#2#1#8#1#Absolute#"
    "Skip TradFi Perps#On#On#Off#"
    "Auto Update TradFi Coins#True#True#"
    "Catalog Refresh Times (UTC)#00:25, 12:25#00:25, 12:25#"
    "Min OI USDT (store filter, 0=off)#5000000#5000000#0#500000000#500000#Absolute#"
    "Min Volume 24h USDT (0=off)#0#0#0#500000000#1000000#Absolute#"
    "Max Deep Coins (0=all)#80#80#0#2000#10#Absolute#"
    "Parallel Exchanges#4#4#1#8#1#Absolute#"
    "Light Pass (bulk OI)#True#True#"
    "API Request Delay (ms)#300#300#0#5000#50#Absolute#"
    "Scan Hang Timeout (min)#20#20#5#120#5#Absolute#"
    "Fetch Market Metrics (OI/L/S)#True#True#"
    "Exchange Id 1#binance#binance#"
    "Exchange Id 2#bybit#bybit#"
    "Exchange Id 3#okx#okx#"
    "Exchange Id 4#bitget#bitget#"
    "Exchange Id 5##binance#"
    "Exchange Id 6##bybit#"
    "Exchange Id 7##okx#"
    "Exchange Id 8##bitget#"
)

$paramPath = Join-Path $Engine ($BotName + "Parametrs.txt")
Set-Content -Path $paramPath -Value $paramLines -Encoding UTF8
Write-Host "Wrote $paramPath (Regime=$regime, Coin Source=$CoinSource)"

$keeper = Join-Path $Engine "SettingsRealKeeper.txt"
$keeperText = [System.IO.File]::ReadAllText($keeper)
if ($keeperText -notmatch [regex]::Escape($BotName + "@PumpDumpSnapshotCollectorBot@")) {
    if (-not $keeperText.EndsWith("`n") -and -not $keeperText.EndsWith("`r`n")) {
        Add-Content -Path $keeper -Value "" -Encoding UTF8
    }
    Add-Content -Path $keeper -Value $KeeperLine -Encoding UTF8
    Write-Host "Appended keeper: $KeeperLine"
} else {
    Write-Host "Keeper already has $BotName"
}

if (-not $SkipRestart) {
    Write-Host "Starting OsEngine..."
    & (Join-Path $PSScriptRoot "Start-TestOsEngine.ps1")
    Start-Sleep -Seconds 20

    $logDir = Join-Path $Engine "Log"
    $log = Get-ChildItem $logDir -Filter ($BotName + "Log_*.txt") -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($null -ne $log) {
        Write-Host ("Tail " + $log.Name)
        Get-Content $log.FullName -Tail 30 -Encoding UTF8
    } else {
        Write-Host "WARN: no collector log yet - check bot list UI"
        Get-ChildItem $logDir -Filter "*Log_*.txt" | Sort-Object LastWriteTime -Descending |
            Select-Object -First 8 Name, LastWriteTime | Format-Table -AutoSize
    }
}
