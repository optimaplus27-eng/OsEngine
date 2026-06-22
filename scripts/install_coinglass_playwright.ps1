# Установка Playwright для FundingShortListSignalCarryTradeBot (CoinGlass scraper).
# Запуск: powershell -ExecutionPolicy Bypass -File scripts\install_coinglass_playwright.ps1

param(
    [string]$PythonExe = "python",
    [string]$ProjectPath = "C:\FundingArbitrageSignalsBot"
)

$ErrorActionPreference = "Stop"

Write-Host "=== CoinGlass Playwright Setup ===" -ForegroundColor Cyan
Write-Host "Python: $PythonExe"
Write-Host "Project: $ProjectPath"
Write-Host ""

& $PythonExe --version
if ($LASTEXITCODE -ne 0) {
    throw "Python not found: $PythonExe"
}

Write-Host ""
Write-Host "[1/3] Installing playwright package..." -ForegroundColor Yellow
& $PythonExe -m pip install --upgrade playwright
if ($LASTEXITCODE -ne 0) {
    throw "pip install playwright failed"
}

Write-Host ""
Write-Host "[2/3] Installing Chromium browser..." -ForegroundColor Yellow
& $PythonExe -m playwright install chromium
if ($LASTEXITCODE -ne 0) {
    throw "playwright install chromium failed"
}

Write-Host ""
Write-Host "[3/3] Verifying CoinGlass scraper..." -ForegroundColor Yellow
$verifyScript = @"
import asyncio
import sys
sys.path.insert(0, r'$($ProjectPath.Replace('\', '\\'))')
from scripts.coinglass_scraper import parse_coinglass_frarbitrage

async def main():
    symbols = await parse_coinglass_frarbitrage(top_n=3)
    print('OK:', symbols)

asyncio.run(main())
"@

$tempPy = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "coinglass_verify_$([guid]::NewGuid().ToString('N')).py")
Set-Content -Path $tempPy -Value $verifyScript -Encoding UTF8
try {
    Push-Location $ProjectPath
    & $PythonExe $tempPy
    if ($LASTEXITCODE -ne 0) {
        throw "CoinGlass scraper verification failed"
    }
}
finally {
    Pop-Location
    if (Test-Path $tempPy) { Remove-Item $tempPy -Force }
}

Write-Host ""
Write-Host "=== Playwright setup complete ===" -ForegroundColor Green
