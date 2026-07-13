# Start OsEngine.exe from OsEngine-master — TEST only (-robotslight).
# Allows a second OsEngine instance when live runs from C:\OsEngine-master (other directory).
param(
    [switch]$Quiet
)

$ErrorActionPreference = "Stop"
$Root = Split-Path $PSScriptRoot -Parent
$TestExeDir = Join-Path $Root "project\OsEngine\bin\Debug"
$TestExePath = Join-Path $TestExeDir "OsEngine.exe"
$LiveExeDir = "C:\OsEngine-master\project\OsEngine\bin\Debug"

function Get-OsEngineFromDirectory {
    param([string]$DirectoryPath)

    if ([string]::IsNullOrWhiteSpace($DirectoryPath) -or -not (Test-Path $DirectoryPath)) {
        return $null
    }

    $normalizedDir = [System.IO.Path]::GetFullPath($DirectoryPath).TrimEnd('\')
    return Get-Process OsEngine -ErrorAction SilentlyContinue | Where-Object {
        try {
            if ([string]::IsNullOrWhiteSpace($_.Path)) { return $false }
            $procDir = [System.IO.Path]::GetFullPath((Split-Path $_.Path -Parent)).TrimEnd('\')
            return $procDir -ieq $normalizedDir
        }
        catch {
            return $false
        }
    } | Select-Object -First 1
}

if (-not (Test-Path $TestExePath)) {
    throw "TEST OsEngine.exe not found. Build: dotnet build project\OsEngine\OsEngine.csproj -c Debug"
}

$existingTest = & (Join-Path $PSScriptRoot "Get-TestOsEngineProcess.ps1")
if ($existingTest) {
    if (-not $Quiet) {
        Write-Host "TEST OsEngine already running PID=$($existingTest.Id)"
        Write-Host "Dir: $([System.IO.Path]::GetFullPath($TestExeDir))"
    }
    exit 0
}

$live = Get-OsEngineFromDirectory -DirectoryPath $LiveExeDir
if ($live -and -not $Quiet) {
    Write-Host "Live OsEngine running PID=$($live.Id) (C:\OsEngine-master) - left untouched"
}

if (-not $Quiet) {
    Write-Host "Starting TEST OsEngine -robotslight ..."
    Write-Host "Exe: $TestExePath"
}

Start-Process `
    -FilePath $TestExePath `
    -WorkingDirectory $TestExeDir `
    -ArgumentList "-robotslight"

Start-Sleep -Seconds 2
$started = & (Join-Path $PSScriptRoot "Get-TestOsEngineProcess.ps1")
if (-not $started) {
    throw "TEST OsEngine failed to start from $TestExeDir"
}

if (-not $Quiet) {
    Write-Host "TEST OsEngine started PID=$($started.Id)"
}
