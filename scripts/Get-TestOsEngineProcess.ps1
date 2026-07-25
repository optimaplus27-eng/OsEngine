# Returns OsEngine.exe process from THIS tree's build only (null if not running).
$Root = Split-Path $PSScriptRoot -Parent
$TestExeDir = (Join-Path $Root "project\OsEngine\bin\Debug")
$normalizedDir = [System.IO.Path]::GetFullPath($TestExeDir).TrimEnd('\')

Get-Process OsEngine -ErrorAction SilentlyContinue | Where-Object {
    try {
        if ([string]::IsNullOrWhiteSpace($_.Path)) { return $false }
        $procDir = [System.IO.Path]::GetFullPath((Split-Path $_.Path -Parent)).TrimEnd('\')
        return $procDir -ieq $normalizedDir
    }
    catch {
        return $false
    }
} | Select-Object -First 1
