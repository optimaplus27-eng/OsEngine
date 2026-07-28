# Wire PumpDumpSnapshotCollectorBot for 7-14 day hit-rate calibration.
param(
    [string]$BotName = "PD Snapshot",
    [switch]$KeepRegimeOff,
    [switch]$SkipRestart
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
$coins = "BTC,ETH,SOL,XRP,DOGE,ADA,AVAX,LINK,DOT,NEAR"

# Param format matches OsEngine StrategyParameter.GetStringToSave / LoadParamFromString.
# Exchange Count must be 4 so constructor creates Exchange Id 1..4 before load of those lines.
$paramLines = @(
    "Exchange Count#4#4#1#8#1#Absolute#"
    "Regime#$regime#Off#On#"
    "Snapshot Output Dir#$SnapshotDir#$SnapshotDir#"
    "Scan Interval (min)#15#15#1#240#1#Absolute#"
    "Coin List (CSV)#$coins#$coins#"
    "Min OI USDT (store filter, 0=off)#5000000#5000000#0#500000000#500000#Absolute#"
    "API Request Delay (ms)#300#300#0#5000#50#Absolute#"
    "Scan Hang Timeout (min)#20#20#5#120#5#Absolute#"
    "Fetch Market Metrics (OI/L/S)#True#True#"
    "Exchange Id 1#binance#binance#"
    "Exchange Id 2#bybit#bybit#"
    "Exchange Id 3#okx#okx#"
    "Exchange Id 4#bitget#bitget#"
)

$paramPath = Join-Path $Engine ($BotName + "Parametrs.txt")
Set-Content -Path $paramPath -Value $paramLines -Encoding UTF8
Write-Host "Wrote $paramPath (Regime=$regime)"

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
