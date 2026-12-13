# probe-bigdata.ps1 - large-history stress curve (research report P1, section 3).
#
# The DEBUG command "bigdata" seeds the store up to SHIYU_PROBE_COUNT entries
# (default 20000; freshly seeded each run), then measures three things:
#   - WPF summon latency, 3 runs including cold with a local receiver anchor
#   - search latency on four terms (the same path the library window uses)
#   - a 7-day retention sweep over the backdated spread, timed
#
# Budgets (calibrated on the reference machine; revisit after hardware changes):
#   - summon max <= 2000 ms   (the list is virtualized: size must not matter)
#   - search max <= 500 ms    (Find page of 100 plus CountMatching)
#   - retention sweep <= 10 s over ~17k deletions
#
# Not part of run-all. Desktop focus acceptance uses measure-hot-summon.
#
# ASCII only (see lib.ps1 header).

param([string]$Exe = '', [ValidateRange(1000,1000000)][int]$Count = 20000)

. (Join-Path $PSScriptRoot 'lib.ps1')

if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks

$dataDir = Join-Path $env:TEMP 'shiyu-probe-run\bigdata'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dataDir 'bigdata.log'
Remove-Item $log -ErrorAction SilentlyContinue

$p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd 'bigdata' -Text 'local-focus' -ExtraEnv @{
    SHIYU_PROBE_COUNT = "$Count"
    SHIYU_PROBE_CLIPBOARD = '0'
    SHIYU_FAKE_BACKEND = '1'
}
try {
    $deadline = (Get-Date).AddSeconds(600)
    while (-not $p.HasExited -and (Get-Date) -lt $deadline) {
        if ((Test-Path $log) -and (Select-String -Path $log -Pattern '^done' -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 500
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}
if (-not (Test-Path $log)) {
    Add-Check 'flow:bigdata-completes' 'FAIL' 'the command wrote no log'
    Add-Check 'perf:bigdata-summon' 'FAIL' 'no log'
    Add-Check 'perf:bigdata-search' 'FAIL' 'no log'
    Add-Check 'perf:bigdata-retention' 'FAIL' 'no log'
    return $script:Checks
}

$summons = @()
$searches = @()
$retentionMs = -1
$retentionCount = -1
$expected = -1
$intact = $false
$lines = @(Get-Content $log -Encoding UTF8)
foreach ($line in $lines) {
    if ($line -match '^summon\|run=\d+\|ms=([\d.]+)') { $summons += [double]$Matches[1] }
    if ($line -match '^search\|hits=\d+\|ms=([\d.]+)') { $searches += [double]$Matches[1] }
    if ($line -match '^retention\|ms=([\d.]+)\|count=(\d+)\|expected=(\d+)\|intact=(True|False)$') {
        $retentionMs = [double]$Matches[1]
        $retentionCount = [int]$Matches[2]
        $expected = [int]$Matches[3]
        $intact = $Matches[4] -eq 'True'
    }
}

$ok = ($lines -contains 'done') -and -not ($lines -match '^(error|aborted)\|') -and
    ($lines -match "^seed\|count=$Count\|") -and $summons.Count -eq 3 -and $searches.Count -eq 4 -and $expected -gt 0
$detail = if ($ok) { "seeded and measured on $Count entries" } else { "incomplete run: $($lines -join ', ')" }
Add-Check 'flow:bigdata-completes' $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

$maxSummon = if ($summons.Count -gt 0) { ($summons | Measure-Object -Maximum).Maximum } else { -1 }
$ok = $summons.Count -eq 3 -and ($maxSummon -gt 0) -and ($maxSummon -le 2000)
Add-Check 'perf:bigdata-summon' $(if ($ok) { 'PASS' } else { 'FAIL' }) "summon max over 3 runs: $maxSummon ms (budget 2000)"

$maxSearch = if ($searches.Count -gt 0) { ($searches | Measure-Object -Maximum).Maximum } else { -1 }
$ok = $searches.Count -eq 4 -and ($maxSearch -ge 0) -and ($maxSearch -le 500)
Add-Check 'perf:bigdata-search' $(if ($ok) { 'PASS' } else { 'FAIL' }) "search max over 4 terms: $maxSearch ms (budget 500)"

$ok = $intact -and $expected -gt 0 -and $expected -lt $Count -and $retentionCount -eq $expected -and
    ($retentionMs -gt 0) -and ($retentionMs -le 10000)
Add-Check 'perf:bigdata-retention' $(if ($ok) { 'PASS' } else { 'FAIL' }) "7-day sweep: $retentionMs ms (budget 10000), retained $retentionCount/$expected, exact ids $intact"

return $script:Checks
