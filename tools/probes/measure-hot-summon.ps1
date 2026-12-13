# measure-hot-summon.ps1 - the hot path (review 2026-10-16 F-21; ADR-0006's real metric):
# with Shiyu already running, how long from "quick paste" until the bar is visible and its
# list laid out.
#
# Method: one probe instance on an isolated seeded data dir runs the DEBUG command
# "summon-timing". Use an idle interactive desktop. A private receiver owns focus
# between samples. Losing focus to another app or typing aborts the run.
# Per mode: 20k entries, one warm-up, 100 measured summons, 400 ms between them.
# Short runs are smoke tests only. The 150 ms P95 gate applies to full runs.
#
# ASCII only (see lib.ps1 header).

param([string]$Exe = '', [ValidateRange(1,100)][int]$Runs = 100, [switch]$Software, [switch]$LocalFocus,
    [string]$MetricsFile = '', [string]$EnvironmentTag = 'local')

. (Join-Path $PSScriptRoot 'lib.ps1')

if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
if (-not (Test-Path $Exe)) { throw "probe exe not found: $Exe (build src\Shiyu.App -c Debug first)" }

$mode = if ($Software) { 'software' } else { 'default' }
$focus = if ($LocalFocus) { 'wpf' } else { 'desktop' }
$session = $null
$recorded = $false
if ($MetricsFile) {
    . (Join-Path $PSScriptRoot '..\benchmarks\metrics.ps1')
    $session = New-PerfSession $Exe $mode $EnvironmentTag
}
trap {
    if ($session -and !$recorded) {
        Write-PerfRows $MetricsFile @(foreach ($policy in 'lightweight','steady') {
            New-PerfMissing $session 'bar.hot.p95' "$focus-20000-$policy" 'INCOMPLETE'
        })
    }
    throw $_
}
$dataDir = Join-Path $env:TEMP "shiyu-probe-run\summon-timing-$mode-$focus"
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dataDir 'summon-timing.log'
Remove-Item $log -ErrorAction SilentlyContinue

$intent = if ($LocalFocus) { 'local-focus' } else { 'desktop' }
$p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd 'summon-timing' -Item "$Runs" -Text $intent -ExtraEnv @{
    SHIYU_SOFTWARE_RENDER = $(if ($Software) { '1' } else { '0' })
    SHIYU_PROBE_CLIPBOARD = '0'
    SHIYU_FAKE_BACKEND = '1'
}
try {
    $deadline = (Get-Date).AddSeconds(360)
    while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 250 }
} finally {
    if ($p) { Stop-ProbeApp $p }
}

if (-not (Test-Path $log)) { throw 'no summon timing log; probe exited early or timed out' }
$lines = @(Get-Content $log -Encoding UTF8)
$lines | Where-Object { $_ -notmatch '^summon\|' }
"raw samples: $log"
$render = if ($Software) { 'SoftwareOnly' } else { 'Default' }
if ($lines -match '^(error|aborted)\|' -or $lines[-1] -ne 'done' -or @($lines -eq 'done').Count -ne 1 -or
    $lines -notcontains "focus=$focus" -or @($lines -match '^focus=').Count -ne 1 -or
    @($lines -match '^seed\|').Count -ne 1 -or $lines[0] -notmatch "^seed\|rows=20000\|runs=$Runs\|render=$render\|tier=[0-2]$" -or
    @($lines -match '^summon\|').Count -ne 2 * $Runs -or
    @($lines -match '^query\|').Count -ne 8 -or @($lines -match '^query\|hits=[1-9]\d*\|ms=\d+\.\d+$').Count -ne 8 -or
    @($lines -match '^input\|').Count -ne 8) {
    throw 'incomplete timing run; do not count it as a pass'
}
foreach ($inputLine in ($lines -match '^input\|')) {
    if ($inputLine -notmatch '^input\|wait=(\d+\.\d+)\|apply=(\d+\.\d+)\|layout=(\d+\.\d+)\|total=(\d+\.\d+)$' -or
        [double]$Matches[4] -le 0 -or [Math]::Abs([double]$Matches[4] - [double]$Matches[1] - [double]$Matches[2] - [double]$Matches[3]) -gt 0.021) {
        throw 'inconsistent search input timing'
    }
}
$summary = @()
foreach ($policy in 'lightweight', 'steady') {
    $samples = @($lines -match "^summon\|.*\|mode=$policy\|")
    $stats = @($lines -match "^$policy\|runs=$Runs\|")
    if ($samples.Count -ne $Runs -or $stats.Count -ne 1) {
        throw "missing samples for $policy"
    }
    $times = @(for ($i = 1; $i -le $Runs; $i++) {
        if ($samples[$i - 1] -notmatch "^summon\|run=$i\|ms=(\d+\.\d+)\|mode=$policy\|show=(\d+\.\d+)\|layout=(\d+\.\d+)$") {
            throw "invalid or out-of-order sample $i for $policy"
        }
        $ms = [double]$Matches[1]
        if ($ms -le 0 -or [Math]::Abs($ms - [double]$Matches[2] - [double]$Matches[3]) -gt 0.002) {
            throw "inconsistent phase timing in $policy sample $i"
        }
        $ms
    })
    $sorted = @($times | Sort-Object)
    $p95 = $sorted[[int][Math]::Ceiling($Runs * .95) - 1]
    $p50 = $sorted[[int][Math]::Ceiling($Runs * .5) - 1]
    if ($stats[0] -notmatch '\|p50=(\d+\.\d+)\|p95=(\d+\.\d+)\|max=(\d+\.\d+)\|within=(True|False)$' -or
        [Math]::Abs($p50 - [double]$Matches[1]) -gt 0.006 -or [Math]::Abs($p95 - [double]$Matches[2]) -gt 0.006 -or
        [Math]::Abs($sorted[-1] - [double]$Matches[3]) -gt 0.006 -or (($p95 -le 150) -ne ($Matches[4] -eq 'True'))) {
        throw "invalid P95 summary for $policy"
    }
    $summary += [pscustomobject]@{
        mode=$policy; p50=$p50; p95=$p95; max=$sorted[-1]
        within=($p95 -le 150); samplesMs=$times
    }
}
$stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff')
$report = Join-Path $dataDir "summon-$stamp.json"
[pscustomobject]@{
    utc=$stamp; render=$render; focus=$focus; rows=20000; runsPerMode=$Runs; modes=$summary
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $report -Encoding UTF8
"timing report: $report"
if ($session) {
    $rows = @(foreach ($s in $summary) {
        New-PerfDistribution $session 'bar.hot.p95' "$focus-20000-$($s.mode)" $s.samplesMs
    })
    Write-PerfRows $MetricsFile $rows
    $recorded = $true
    $rows | ForEach-Object { $_ | ConvertTo-Json -Compress }
}
if ($LocalFocus) { 'WPF only: private receiver anchor; not desktop focus acceptance' }
if ($Runs -lt 100) { 'SMOKE ONLY: fewer than 100 samples per mode' }
elseif ($summary.within -contains $false) { throw 'warm summon P95 exceeded 150 ms' }
