# Start OsEngine.exe with -robotslight from this tree.
# Single-instance guard: refuse if ANY other OsEngine.exe is already running
# (same public IP → Binance/Bitget 429 / rate-limit storms).
param(
    [switch]$Quiet
)

$ErrorActionPreference = "Stop"
$Root = Split-Path $PSScriptRoot -Parent
$TestExeDir = Join-Path $Root "project\OsEngine\bin\Debug"
$TestExePath = Join-Path $TestExeDir "OsEngine.exe"

function Get-OsEngineProcessInfos {
    $procs = @(Get-Process OsEngine -ErrorAction SilentlyContinue)
    $result = @()
    foreach ($p in $procs) {
        try {
            if ([string]::IsNullOrWhiteSpace($p.Path)) { continue }
            $procDir = [System.IO.Path]::GetFullPath((Split-Path $p.Path -Parent)).TrimEnd('\')
            $result += [pscustomobject]@{
                Id      = $p.Id
                Path    = $p.Path
                Dir     = $procDir
                StartTime = $p.StartTime
            }
        }
        catch {
            # Access denied / exited — skip
        }
    }
    return $result
}

if (-not (Test-Path $TestExePath)) {
    throw "TEST OsEngine.exe not found. Build: dotnet build project\OsEngine\OsEngine.csproj -c Debug"
}

$normalizedTestDir = [System.IO.Path]::GetFullPath($TestExeDir).TrimEnd('\')
$running = @(Get-OsEngineProcessInfos)

$sameDir = @($running | Where-Object { $_.Dir -ieq $normalizedTestDir })
if ($sameDir.Count -gt 0) {
    if (-not $Quiet) {
        Write-Host "OsEngine already running from this tree PID=$($sameDir[0].Id)"
        Write-Host "Dir: $normalizedTestDir"
    }
    exit 0
}

$foreign = @($running | Where-Object { $_.Dir -ine $normalizedTestDir })
if ($foreign.Count -gt 0) {
    $details = ($foreign | ForEach-Object { "PID=$($_.Id) path=$($_.Path)" }) -join "; "
    throw @"
Refuse start: another OsEngine already running ($details).
Same public IP → exchange rate limits (Binance 2400/min, Bitget 429).
Stop the other instance first, then retry.
"@
}

if (-not $Quiet) {
    Write-Host "Starting OsEngine -robotslight ..."
    Write-Host "Exe: $TestExePath"
}

Start-Process `
    -FilePath $TestExePath `
    -WorkingDirectory $TestExeDir `
    -ArgumentList "-robotslight"

Start-Sleep -Seconds 2
$started = @((Get-OsEngineProcessInfos) | Where-Object { $_.Dir -ieq $normalizedTestDir })
if ($started.Count -eq 0) {
    throw "OsEngine failed to start from $TestExeDir"
}

if (-not $Quiet) {
    Write-Host "OsEngine started PID=$($started[0].Id)"
}
