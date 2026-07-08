# Hourly Phase 4 / 4L checks until 24h from manifest start.
param(
    [int]$IntervalMinutes = 60,
    [switch]$Live
)

$Root = Split-Path $PSScriptRoot -Parent
$ReportDir = Join-Path $Root "project\OsEngine\bin\Debug\Engine\Log\Phase4"
$manifest = Join-Path $ReportDir "phase4_manifest.txt"
$checkScript = Join-Path $PSScriptRoot "Invoke-Phase4Check.ps1"

if (-not (Test-Path $manifest)) {
    Write-Host "Run Start-Phase4Validation.ps1 first"
    exit 1
}

$text = Get-Content $manifest -Raw
if ($text -match "Mode:\s+Live") {
    $Live = $true
}

if ($text -notmatch "Ends UTC:\s+(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})") {
    Write-Host "Cannot parse end time from manifest"
    exit 1
}
$endUtc = [DateTime]::ParseExact($Matches[1], "yyyy-MM-dd HH:mm:ss", $null, [Globalization.DateTimeStyles]::AssumeUniversal)

$modeLabel = if ($Live) { "4L-live" } else { "4-paper" }
Write-Host "Phase $modeLabel hourly monitor until $endUtc UTC"

while ([DateTime]::UtcNow -lt $endUtc) {
    $left = ($endUtc - [DateTime]::UtcNow).TotalMinutes
    $sleepMin = [Math]::Min($IntervalMinutes, [Math]::Max(5, $left))
    Start-Sleep -Seconds ([int]($sleepMin * 60))
    if ([DateTime]::UtcNow -ge $endUtc) { break }
    $checkArgs = @{ WriteReport = $true }
    if ($Live) { $checkArgs["Live"] = $true }
    & $checkScript @checkArgs
}

$finalScript = Join-Path $PSScriptRoot "Invoke-Phase4FinalSummary.ps1"
if (Test-Path $finalScript) {
    & $finalScript
}
else {
    Write-Host "Phase 4 24h window ended. Run Invoke-Phase4FinalSummary.ps1"
}
