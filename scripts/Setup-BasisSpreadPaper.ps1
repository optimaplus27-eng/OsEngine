# Wire BasisSpreadBot paper instance from live PricePNL screener/params.
param(
    [switch]$KeepRegimeOff,
    [switch]$SkipConnectors
)

$ErrorActionPreference = "Stop"
$Root = Split-Path $PSScriptRoot -Parent
$Engine = Join-Path $Root "project\OsEngine\bin\Debug\Engine"
$SrcName = "PricePNL"
$DstName = "BasisSpreadBot"

Write-Host "Stopping OsEngine (this tree)..."
& (Join-Path $PSScriptRoot "Stop-TestOsEngine.ps1")

function Set-ParamLine {
    param([string[]]$lines, [string]$name, [string]$newValuePart)
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i].StartsWith($name + "#")) {
            $parts = $lines[$i] -split "#"
            if ($parts.Count -ge 2) {
                $parts[1] = $newValuePart
                $lines[$i] = ($parts -join "#")
            }
            return ,$lines
        }
    }
    return ,$lines
}

$paramPath = Join-Path $Engine ($DstName + "Parametrs.txt")
if (-not (Test-Path $paramPath)) {
    throw "Missing $paramPath - create bot in UI first"
}

$regimeValue = "On"
if ($KeepRegimeOff) { $regimeValue = "Off" }

$lines = @(Get-Content $paramPath -Encoding UTF8)
$lines = Set-ParamLine $lines "Paper Trading" "True"
$lines = Set-ParamLine $lines "Regime" $regimeValue
$lines = Set-ParamLine $lines "Signals Path" "C:\FundingArbitrageSignalsBot\data\signals\current.csv"
$lines = Set-ParamLine $lines "Volume" "20"
$lines = Set-ParamLine $lines "Slippage %" "0,025"
$lines = Set-ParamLine $lines "Close Slippage %" "0,025"
$lines = Set-ParamLine $lines "API Request Delay (ms)" "100"
$lines = Set-ParamLine $lines "Commission Ex1%" "0,05"
$lines = Set-ParamLine $lines "Commission Ex2%" "0,055"
$lines = Set-ParamLine $lines "Commission Ex3%" "0,05"
$lines = Set-ParamLine $lines "Commission Ex4%" "0,06"
$lines = Set-ParamLine $lines "Max Entry Price Spread Filter" "False"
$lines = Set-ParamLine $lines "Enable Debug Logs" "True"
$lines = Set-ParamLine $lines "Skip TradFi Perps" "On"
$lines = Set-ParamLine $lines "Max Warm Coins (0=all)" "8"
$lines = Set-ParamLine $lines "Priority Mode" "Best PNL"
$lines = Set-ParamLine $lines "Min PNL % (after fees)" "0,05"
Set-Content -Path $paramPath -Value $lines -Encoding UTF8
Write-Host ("Updated params: Paper=True Regime=" + $regimeValue)

for ($t = 0; $t -le 3; $t++) {
    $src = Join-Path $Engine ($SrcName + "tab" + $t + "ScreenerSet.txt")
    $dst = Join-Path $Engine ($DstName + "tab" + $t + "ScreenerSet.txt")
    if (-not (Test-Path $src)) { throw "Missing $src" }
    Copy-Item -Path $src -Destination $dst -Force
    Write-Host ("Copied ScreenerSet tab" + $t)
}

if (-not $SkipConnectors) {
    $copied = 0
    $pattern = '^\d+ ' + [regex]::Escape($SrcName) + 'tab\d+(ConnectorPrime|StrategSettings)\.txt$'
    Get-ChildItem $Engine -File | Where-Object { $_.Name -match $pattern } | ForEach-Object {
        $newName = $_.Name.Replace($SrcName, $DstName)
        Copy-Item $_.FullName (Join-Path $Engine $newName) -Force
        $copied++
    }
    Write-Host ("Copied connector/strateg files: " + $copied)
}

$keeper = Join-Path $Engine "SettingsRealKeeper.txt"
$keeperLines = @(Get-Content $keeper -Encoding UTF8)
$hasBot = $false
foreach ($kl in $keeperLines) {
    if ($kl.StartsWith($DstName + "@FundingSignalBasisSpreadBot@")) { $hasBot = $true }
}
if (-not $hasBot) {
    Add-Content $keeper ($DstName + "@FundingSignalBasisSpreadBot@False@") -Encoding UTF8
    Write-Host "Appended keeper line"
} else {
    Write-Host "Keeper OK"
}

Write-Host "Starting OsEngine..."
& (Join-Path $PSScriptRoot "Start-TestOsEngine.ps1")
Start-Sleep -Seconds 10

$logDir = Join-Path $Engine "Log"
$log = Get-ChildItem $logDir -Filter ($DstName + "Log_*.txt") -ErrorAction SilentlyContinue |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if ($null -ne $log) {
    Write-Host ("Tail " + $log.Name)
    Get-Content $log.FullName -Tail 40 -Encoding UTF8
} else {
    Write-Host "WARN: no log yet"
}
