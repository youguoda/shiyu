# Move isolated, non-activating windows only. Do not change display settings.
#
# The producer (src/Shiyu.App/MonitorProbes.cs) logs screens=<n>, one
# visit<i>.<check>=True|False line per monitor visit (plus the synthetic extra
# visit), mixed=True|False, isolated=True|False and finally done.
#
# Check IDs:
#   - flow:monitors-visit<i>.<check>  the real per-visit geometry assertions
#     (bar/panel/badge/reverse fitted, origin, reflow, drop, wheel, dock, ...)
#   - flow:monitors-isolated          no settings, clipboard, paste or store
#     side effects leaked
#   - flow:monitors-cross             aggregate: PASS only when at least two
#     monitors were visited AND every per-visit assertion passed; SKIP when the
#     machine has fewer than two monitors (no cross-screen visit exists to
#     assert); FAIL when multi-monitor was available but an assertion failed
#   - flow:monitors-mixed             aggregate: PASS only when the producer
#     saw different display scales AND every per-visit assertion passed; SKIP
#     when all displays share one scale (nothing mixed to assert); FAIL when
#     mixed scales existed but an assertion failed
#   - flow:monitors-run               emitted only on failure of the run/log
#     gate; a clean run has no such row (common probe pattern)
# These are not phantom IDs: on a single-scale single-monitor machine cross
# and mixed are intentionally SKIP (never PASS); on a multi-monitor/scale
# machine they assert the aggregated result.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\monitors'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'monitors.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'monitors' -ExtraEnv @{
    SHIYU_FAKE_BACKEND = '1'
    SHIYU_PROBE_CLIPBOARD = '0'
}
try {
    $deadline = (Get-Date).AddSeconds(60)
    while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 250
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}
$lines = @(if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' })
if ($lines[-1] -ne 'done' -or ($lines -match '^error=') -or $lines[0] -notmatch '^screens=([1-9]\d*)$') {
    Add-Check 'flow:monitors-run' 'FAIL' ("incomplete: " + (($lines -match '^error=') -join ', '))
    return $script:Checks
}
$n = [int]$Matches[1]
$failed = New-Object System.Collections.ArrayList
function Check-Monitor([string]$key) {
    $ok = ($lines -ccontains "$key=True") -and @($lines -cmatch ('^' + [regex]::Escape($key) + '=')).Count -eq 1
    Add-Check "flow:monitors-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) "geometry: $key"
    if (-not $ok) { [void]$failed.Add($key) }
}
for ($i = 0; $i -le $n; $i++) {
    foreach ($case in 'bar','panel','badge','reverse','barSize','preferred','badgeOffset','reverseWidth','panelWidth',
        'origin','reflow','drop','wheel','square','preview','oneToOne','draft','off','strip','expand','stacked','unstack','restart') {
        Check-Monitor "visit$i.$case"
    }
}
Check-Monitor 'isolated'
if ($n -lt 2) {
    Add-Check 'flow:monitors-cross' 'SKIP' 'Needs multiple monitors'
} elseif ($failed.Count -gt 0) {
    Add-Check 'flow:monitors-cross' 'FAIL' ("{0} geometry check(s) failed across {1} screens: {2}" -f `
        $failed.Count, $n, ($failed -join ', '))
} else {
    Add-Check 'flow:monitors-cross' 'PASS' ("all geometry checks passed across {0} screens ({1} visits)" -f $n, ($n + 1))
}
if ($lines -notcontains 'mixed=True') {
    Add-Check 'flow:monitors-mixed' 'SKIP' 'Needs different display scales'
} elseif ($failed.Count -gt 0) {
    Add-Check 'flow:monitors-mixed' 'FAIL' ("mixed-scale run had {0} geometry check(s) failing: {1}" -f `
        $failed.Count, ($failed -join ', '))
} else {
    Add-Check 'flow:monitors-mixed' 'PASS' ("mixed display scales verified; all geometry checks passed across {0} screens" -f $n)
}
return $script:Checks
