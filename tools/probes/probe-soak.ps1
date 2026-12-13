# probe-soak.ps1 - long-run resource soak (research report P0; the 8-hour
# overnight variant is driven with -Minutes 480 on an idle machine).
#
# The DEBUG command "soak" loops a mixed load - history writes, translation-log
# writes, preview open/close every 5th cycle. -Idle keeps the bar unopened.
# -LocalCopies cycles synthetic text, image and files through ClipboardPipeline
# at 10 second intervals. No system clipboard. Samples every 30 s, no forced GC.
#
# Checks:
#   - flow:soak-completes     the run reached its duration and logged done
#   - perf:soak-workingset    working-set drift within the short-run budget
#                             (60 MB for the default 5 minutes; the overnight
#                             run is judged on its curve, not this gate)
#
# ASCII only (see lib.ps1 header).

param([string]$Exe = '', [ValidateRange(1,1440)][int]$Minutes = 5,
    [switch]$Idle, [switch]$LocalCopies, [switch]$Software)

. (Join-Path $PSScriptRoot 'lib.ps1')
. (Join-Path $PSScriptRoot 'resource-samples.ps1')

if ($Idle -and $LocalCopies) { throw 'choose -Idle or -LocalCopies, not both' }
if (!$LocalCopies -and $Minutes -gt 600) { throw 'only the fixed-rate local copy test supports 24 hours' }
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks

$load = if ($Idle) { 'idle' } elseif ($LocalCopies) { 'copies' } else { 'mixed' }
$render = if ($Software) { 'software' } else { 'default' }
$build = Get-ProbeBuild $Exe $render
$dataDir = Join-Path $env:TEMP "shiyu-probe-run\soak-$load-$render-$([guid]::NewGuid().ToString('N'))"
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dataDir 'soak.log'
$json = Join-Path $dataDir 'soak.json'
Write-Host "Soak samples: $log"

$p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd 'soak' -Text $load -ExtraEnv @{
    SHIYU_PROBE_MINUTES = "$Minutes"
    SHIYU_SOFTWARE_RENDER = $(if ($Software) { '1' } else { '0' })
    SHIYU_PROBE_CLIPBOARD = '0'
    SHIYU_FAKE_BACKEND = '1'
}
try {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $size = 0
    while (!$p.HasExited -and !$p.WaitForExit(90000)) {
        if ($clock.Elapsed.TotalSeconds -gt $Minutes * 60 + 180 -or !(Test-Path -LiteralPath $log)) {
            throw 'soak timed out or never started'
        }
        $length = (Get-Item -LiteralPath $log).Length
        if ($length -le $size) { throw 'no new samples in 90 seconds' }
        $size = $length
    }
    if ($p.ExitCode -ne 0) { throw "probe exit $($p.ExitCode)" }
    $run = Read-ResourceRun $dataDir $load $Minutes $render
    $run | Add-Member NoteProperty build $build
    $run | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $json -Encoding UTF8
} catch {
    Add-Check 'flow:soak-completes' 'FAIL' "incomplete $load run: $($_.Exception.Message); $log"
    Add-Check 'perf:soak-workingset' 'FAIL' 'no valid end-to-end measurement'
    return $script:Checks
} finally {
    if ($p) { Stop-ProbeApp $p }
}

$first = $run.samples[0]
$last = $run.samples[-1]
Add-Check 'flow:soak-completes' 'PASS' "$load $render $Minutes min; samples=$($run.samples.Count) recorded=$($run.recorded) errors=$($run.errors); CPU $($run.cpuDeltaMs) ms; handles $($first.handles) -> $($last.handles); $json"
Add-Check 'perf:soak-workingset' $(if ($run.driftMiB -gt 60) { 'FAIL' } else { 'PASS' }) "drift $($run.driftMiB) MiB (first $($first.wsMiB), last $($last.wsMiB)); 60 MiB screening limit only"
if ($Idle) {
    if ($Minutes -lt 60) { Add-Check 'perf:soak-idle-hour' 'SKIP' 'SMOKE: fewer than 60 minutes' }
    else {
        $hour = $run.samples[120].wsMiB
        Add-Check 'perf:soak-idle-hour' $(if ($hour -le 120) { 'PASS' } else { 'FAIL' }) "one hour: $hour MiB, budget 120 MiB"
    }
}
if ($LocalCopies) {
    if ($Minutes -ne 1440) { Add-Check 'perf:soak-copies-day' 'SKIP' 'SMOKE: fewer than 24 hours' }
    else {
        $ok = 5*$last.wsMiB -le 6*$first.wsMiB
        Add-Check 'perf:soak-copies-day' $(if ($ok) { 'PASS' } else { 'FAIL' }) "24 h local copies: growth $($run.growthPercent)%, budget 20%; not system clipboard"
    }
}

return $script:Checks
