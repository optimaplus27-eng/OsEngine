# Stop OsEngine.exe that belongs to THIS tree's bin\Debug (matched by path, not a global taskkill).
# Single-instance topology: there is only one OsEngine tree now.
param(
    [int]$WaitSeconds = 15
)

$ErrorActionPreference = "Stop"
$Root = Split-Path $PSScriptRoot -Parent
$TestExeDir = (Join-Path $Root "project\OsEngine\bin\Debug")
$TestExePath = Join-Path $TestExeDir "OsEngine.exe"

function Get-TestOsEngineProcesses {
    $procs = @(Get-Process OsEngine -ErrorAction SilentlyContinue)
    if ($procs.Count -eq 0) { return @() }

    $normalizedDir = [System.IO.Path]::GetFullPath($TestExeDir).TrimEnd('\')
    return @($procs | Where-Object {
        try {
            if ([string]::IsNullOrWhiteSpace($_.Path)) { return $false }
            $procDir = [System.IO.Path]::GetFullPath((Split-Path $_.Path -Parent)).TrimEnd('\')
            return $procDir -ieq $normalizedDir
        }
        catch {
            return $false
        }
    })
}

$deadline = [DateTime]::UtcNow.AddSeconds($WaitSeconds)
while ([DateTime]::UtcNow -lt $deadline) {
    $targets = Get-TestOsEngineProcesses
    if ($targets.Count -eq 0) {
        return
    }

    foreach ($p in $targets) {
        Write-Host "Stopping TEST OsEngine PID=$($p.Id) ($TestExePath)"
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
    }

    Start-Sleep -Seconds 2
}

$remaining = Get-TestOsEngineProcesses
if ($remaining.Count -gt 0) {
    $ids = ($remaining | ForEach-Object { $_.Id }) -join ", "
    throw "OsEngine still running (PIDs: $ids). Only the process from this tree's bin\Debug is targeted (matched by path)."
}
