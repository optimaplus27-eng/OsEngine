# Aggregate Phase 4 hourly reports after 24h window.
param(
    [string]$EngineDir = "",
    [string]$ManifestPath = ""
)

$ErrorActionPreference = "Continue"
$Root = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($EngineDir)) {
    $EngineDir = Join-Path $Root "project\OsEngine\bin\Debug\Engine"
}
$ReportDir = Join-Path $EngineDir "Log\Phase4"
if ([string]::IsNullOrWhiteSpace($ManifestPath)) {
    $ManifestPath = Join-Path $ReportDir "phase4_manifest.txt"
}
$LedgerDir = Join-Path $EngineDir "Log\FundingLedger"
$outFile = Join-Path $ReportDir ("final_summary_{0}.txt" -f ([DateTime]::UtcNow.ToString("yyyyMMdd_HHmmss")))

$reports = Get-ChildItem -Path $ReportDir -Filter "check_*.txt" -ErrorAction SilentlyContinue |
    Sort-Object Name

$lines = [System.Collections.Generic.List[string]]::new()
function Add([string]$s) { $lines.Add($s); Write-Host $s }

Add "=== Phase 4 Final Summary ==="
Add "Generated UTC: $([DateTime]::UtcNow.ToString('yyyy-MM-dd HH:mm:ss'))"
if (Test-Path $ManifestPath) {
    Add ""
    Add "--- Manifest ---"
    Get-Content $ManifestPath | ForEach-Object { Add $_ }
}

Add ""
Add "--- Hourly checks: $($reports.Count) reports ---"

$scores = @()
foreach ($r in $reports) {
    $content = Get-Content $r.FullName -ErrorAction SilentlyContinue
    $scoreLine = $content | Where-Object { $_ -match "^Score: (\d+)/(\d+)" } | Select-Object -Last 1
    if ($scoreLine -match "Score: (\d+)/(\d+) passed \(([\d.]+)%\)") {
        $scores += [pscustomobject]@{
            File    = $r.Name
            Pass    = [int]$Matches[1]
            Total   = [int]$Matches[2]
            Percent = [decimal]$Matches[3]
        }
    }
}

if ($scores.Count -gt 0) {
    $avgPct = [math]::Round(($scores | Measure-Object -Property Percent -Average).Average, 1)
    $okHours = ($scores | Where-Object { $_.Percent -ge 85 }).Count
    Add "Checks with score >= 85%: $okHours / $($scores.Count)"
    Add "Average pass rate: $avgPct%"
    Add "Phase 4 pass criterion (>=20/24 @ 85%): $(if ($okHours -ge 20) { 'MET' } else { 'NOT MET' })"
}
else {
    Add "No parseable check_*.txt reports in $ReportDir"
}

Add ""
Add "--- Ledger snapshot ---"
if (Test-Path $LedgerDir) {
    $ledgers = Get-ChildItem $LedgerDir -Filter "*.csv" -ErrorAction SilentlyContinue
    Add "FundingLedger CSV files: $($ledgers.Count)"
    foreach ($f in $ledgers | Select-Object -First 10) {
        Add "  $($f.Name) ($([int]($f.Length/1KB)) KB)"
    }
    if ($ledgers.Count -gt 10) { Add "  ... +$($ledgers.Count - 10) more" }
}
else {
    Add "FundingLedger directory not found (no open positions through settlement, or not yet created)"
}

Add ""
Add "--- Manual follow-up ---"
Add "- Verify Telegram blocks: Текущий settlement (модель) + Накопленный funding (с открытия)"
Add "- If restart test done: confirm restored net matches last ledger CSV row"
$isLive = $false
if (Test-Path $ManifestPath) {
    $manifestText = Get-Content $ManifestPath -Raw -ErrorAction SilentlyContinue
    if ($manifestText -match "Mode:\s+Live") { $isLive = $true }
}
if ($isLive) {
    Add "- Live pass: scale volume gradually; monitor first 3 settlements (PNL + ledger vs exchange)"
}
else {
    Add "- Paper pass: Paper Trading = false, small live size, then Phase 4L or manual monitoring"
}

$lines | Set-Content -Path $outFile -Encoding UTF8
Add ""
Add "Written: $outFile"
