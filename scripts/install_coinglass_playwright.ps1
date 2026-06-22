# Установка Microsoft.Playwright + Chromium для CoinGlass scraper (.NET).
# Запуск из корня репозитория после сборки OsEngine:
#   powershell -ExecutionPolicy Bypass -File scripts\install_coinglass_playwright.ps1

param(
    [string]$BuildDir = "C:\OsEngine-master\project\OsEngine\bin\Debug"
)

$ErrorActionPreference = "Stop"

Write-Host "=== CoinGlass Playwright .NET Setup ===" -ForegroundColor Cyan
Write-Host "Build dir: $BuildDir"
Write-Host ""

$playwrightScript = Join-Path $BuildDir "playwright.ps1"
if (-not (Test-Path $playwrightScript)) {
    Write-Host "playwright.ps1 not found. Building OsEngine..." -ForegroundColor Yellow
    dotnet build "C:\OsEngine-master\project\OsEngine\OsEngine.csproj" -c Debug
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed" }
}

if (-not (Test-Path $playwrightScript)) {
    throw "playwright.ps1 not found at $playwrightScript — build OsEngine first"
}

Write-Host "[1/2] Installing Chromium via Microsoft.Playwright..." -ForegroundColor Yellow
& $playwrightScript install chromium
if ($LASTEXITCODE -ne 0) { throw "playwright install chromium failed" }

Write-Host ""
Write-Host "[2/2] Verifying Chromium launch..." -ForegroundColor Yellow
$verifyCs = @"
using Microsoft.Playwright;
var pw = await Playwright.CreateAsync();
await using var browser = await pw.Chromium.LaunchAsync(new() { Headless = true });
await browser.CloseAsync();
Console.WriteLine("OK");
"@
$verifyDir = Join-Path $env:TEMP "pw_verify_$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $verifyDir | Out-Null
Set-Content (Join-Path $verifyDir "Program.cs") -Value $verifyCs
Set-Content (Join-Path $verifyDir "pw_verify.csproj") -Value @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net9.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.Playwright" Version="1.50.0" />
  </ItemGroup>
</Project>
"@
Push-Location $verifyDir
try {
    dotnet run -c Release
    if ($LASTEXITCODE -ne 0) { throw "Chromium verification failed" }
}
finally {
    Pop-Location
    Remove-Item $verifyDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ""
Write-Host "=== Playwright .NET setup complete ===" -ForegroundColor Green
Write-Host "Python is NOT required for CoinGlass scraping." -ForegroundColor Green
