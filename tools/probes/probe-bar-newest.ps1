# probe-bar-newest.ps1 - the bar opens at the newest entry (user report 2026-10-04:
# "opening the bar sometimes lands at the very bottom, on the oldest entries").
#
# The DEBUG probe command "bar-newest" drives the real paths inside the app. It
# makes the list three pages long, and each path first scrolls it to the bottom:
#   reopen             dismiss + summon, lightweight teardown on (the default)
#   reopen-kept-cards  the same with the teardown off: cards and offset survive
#                      the hide (the old "the bar remembers its scroll" design)
#   copy-while-away    the bar stays open, another window holds the focus, and a
#                      write lands from a pool thread (the clipboard pipeline's
#                      road) - the cause the user actually hit
#   paste-summon       the paste-mode summon over the open resident bar
#   copy-while-in-use  the bar holds the focus when the same write lands: this
#                      one must KEEP the place (skipped when the foreground lock
#                      refused the probe the focus)
# The command logs the scroll state per path into <data dir>\bar-newest.log.
#
# Checks:
#   - window:bar-newest-found          the bar window appeared
#   - data:bar-newest-log              the command walked every path
#   - data:bar-newest-deep:<path>      the list really was scrolled down first
#   - flow:bar-newest:<path>           afterwards the list is back at the top
#   - flow:bar-newest-one-page         back at the top without paging the
#                                      whole history in again on the way
#   - flow:bar-keeps-place-in-use      the in-use write left the place alone
#
# ASCII only (see lib.ps1 header).

param([string]$Exe = '')

. (Join-Path $PSScriptRoot 'lib.ps1')

if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks

$dataDir = Join-Path $env:TEMP ('shiyu-probe-run\bar-newest-' + [guid]::NewGuid().ToString('N'))
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null
# The shared seed normally suppresses hints. Give only this isolated bar
# one remaining hint and verify that the next summon shows the count again.
Set-Content -LiteralPath (Join-Path $dataDir 'hints.json') -Value '{"SummonsLeft":1,"ActionsSeen":0}' -Encoding Ascii
$log = Join-Path $dataDir 'bar-newest.log'

$p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd 'bar-newest' -ExtraEnv @{ SHIYU_PROBE_CLIPBOARD = '0' }
try {
    $hwnd = Wait-ProbeWindow $p.Id 384
    if ($hwnd -eq [IntPtr]::Zero) {
        Add-Check 'window:bar-newest-found' 'FAIL' 'no 384-DIP window of the probe pid'
        return $script:Checks
    }
    Add-Check 'window:bar-newest-found' 'PASS' ("hwnd={0}" -f $hwnd)

    $deadline = (Get-Date).AddSeconds(60)
    while (-not (Test-Path $log) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
} finally {
    if ($p) { Stop-ProbeApp $p }
}

if (-not (Test-Path $log)) {
    Add-Check 'data:bar-newest-log' 'FAIL' 'the command wrote no log within 60s'
    return $script:Checks
}

# "<path> before=<n> offset=<n> loaded=<n> total=<n> active=<True|False>"
$rows = @{}
$lines = @(Get-Content $log -Encoding UTF8)
$footer = @($lines -cmatch '^footer\|')
$early = $footer.Count -eq 1 -and $footer[0] -ceq 'footer|first=True|settled=True|count=True'
Add-Check 'flow:bar-first-footer' $(if ($early) { 'PASS' } else { 'FAIL' }) "$footer"
$many = @($lines -cmatch '^many\|')
$fit = $many.Count -eq 1 -and $many[0] -cmatch '^many\|mixed=True\|pins=\d+\|realized=([1-9]\d*)\|rest=\d+\.\d\|height=\d+\.\d$' -and [int]$Matches[1] -lt 15
Add-Check 'flow:bar-many-pins' $(if ($fit) { 'PASS' } else { 'FAIL' }) "$many"
$keys = @($lines -cmatch '^pinKeys\|')
$walk = $keys.Count -eq 1 -and $keys[0] -ceq 'pinKeys|last=True|ordinary=True|back=True|reset=True'
Add-Check 'flow:bar-pin-navigation' $(if ($walk) { 'PASS' } else { 'FAIL' }) "$keys"
$pinPage = @($lines -cmatch '^pinPage\|')
$paged = $pinPage.Count -eq 1 -and $pinPage[0] -cmatch '^pinPage\|only=True\|first=100\|realized=([1-9]\d*)\|more=True\|loaded=200$' -and [int]$Matches[1] -lt 15
Add-Check 'flow:bar-pin-paging' $(if ($paged) { 'PASS' } else { 'FAIL' }) "$pinPage"
$search = @($lines -cmatch '^pinSearch\|')
$atTop = $search.Count -eq 1 -and $search[0] -cmatch '^pinSearch\|top=True\|pins=[1-9]\d+$'
Add-Check 'flow:bar-pin-search' $(if ($atTop) { 'PASS' } else { 'FAIL' }) "$search"
$deleted = @($lines -cmatch '^pinDelete\|')
$numbered = $deleted.Count -eq 1 -and $deleted[0] -ceq 'pinDelete|first=1|moved=True|numbered=True|after=1|noBlank=True|undo=True'
Add-Check 'flow:bar-pin-numbers' $(if ($numbered) { 'PASS' } else { 'FAIL' }) "$deleted"
$long = @($lines -cmatch '^long\|')
$intact = $long.Count -eq 1 -and $long[0] -cmatch '^long\|original=True\|clipped=True\|bytes=\d+$'
$bounded = $long.Count -eq 1 -and $long[0] -cmatch '\|bytes=([1-9]\d*)$' -and [long]$Matches[1] -lt 65536
Add-Check 'data:bar-long-rows' $(if ($intact) { 'PASS' } else { 'FAIL' }) "$long"
Add-Check 'flow:bar-long-row-allocation' $(if ($bounded) { 'PASS' } else { 'FAIL' }) "$long"
$scroll = @($lines -cmatch '^scroll\|')
$covered = $scroll.Count -eq 1 -and $scroll[0] -cmatch '^scroll\|steps=40\|covered=True\|peak=[1-9]\d*\|p95=\d+\.\d{3}\|max=\d+\.\d{3}$'
Add-Check 'flow:bar-scroll-coverage' $(if ($covered) { 'PASS' } else { 'FAIL' }) "viewport: $scroll"
$light = @($lines -cmatch '^light\|')
$kept = @($lines -cmatch '^kept\|')
$released = $lines[-1] -ceq 'done' -and $light.Count -eq 1 -and $light[0] -ceq 'light|before=267|after=0|released=True'
$retained = $lines[-1] -ceq 'done' -and $kept.Count -eq 1 -and $kept[0] -ceq 'kept|before=267|after=267|cards=267'
Add-Check 'flow:bar-deep-release' $(if ($released) { 'PASS' } else { 'FAIL' }) "$light"
Add-Check 'flow:bar-deep-keep' $(if ($retained) { 'PASS' } else { 'FAIL' }) "$kept"
foreach ($line in $lines) {
    if ($line -match '^(\S+) before=(-?\d+) offset=(-?\d+) loaded=(\d+) total=(\d+) active=(\w+)$') {
        $rows[$Matches[1]] = @{
            Before = [double]$Matches[2]; Offset = [double]$Matches[3]
            Loaded = [int]$Matches[4]; Total = [int]$Matches[5]; Active = ($Matches[6] -eq 'True') }
    }
}

$paths = @('reopen', 'reopen-kept-cards', 'copy-while-away', 'paste-summon', 'copy-while-in-use')
$missing = @($paths | Where-Object { -not $rows.ContainsKey($_) })
if ($missing.Count -gt 0) {
    Add-Check 'data:bar-newest-log' 'FAIL' ("log lacks: {0}" -f ($missing -join ', '))
    return $script:Checks
}
Add-Check 'data:bar-newest-log' 'PASS' ("{0} paths logged" -f $paths.Count)

foreach ($path in $paths) {
    $r = $rows[$path]
    $deep = $r.Before -gt 0
    Add-Check "data:bar-newest-deep:$path" $(if ($deep) { 'PASS' } else { 'FAIL' }) `
        ("offset before the step {0} DIP" -f $r.Before)
    if ($path -eq 'copy-while-in-use') { continue }

    $detail = "offset after {0} DIP, {1} of {2} entries loaded" -f $r.Offset, $r.Loaded, $r.Total
    if (-not $deep) {
        Add-Check "flow:bar-newest:$path" 'SKIP' 'precondition not met'
    } elseif ($r.Offset -eq 0) {
        Add-Check "flow:bar-newest:$path" 'PASS' $detail
    } else {
        Add-Check "flow:bar-newest:$path" 'FAIL' $detail
    }
}

# Back at the top must not mean "paged everything back in first": the stale
# bottom offset, if ever reported, pulls every page in on its way.
$away = $rows['copy-while-away']
$onePage = $away.Loaded -lt $away.Total
Add-Check 'flow:bar-newest-one-page' $(if ($onePage) { 'PASS' } else { 'FAIL' }) `
    ("after the away write {0} of {1} entries loaded" -f $away.Loaded, $away.Total)

$inUse = $rows['copy-while-in-use']
$detail = "offset {0} -> {1} DIP" -f $inUse.Before, $inUse.Offset
if (-not $inUse.Active) {
    Add-Check 'flow:bar-keeps-place-in-use' 'SKIP' "the bar never got the focus (foreground lock); $detail"
} elseif ($inUse.Before -gt 0 -and $inUse.Offset -gt 0) {
    Add-Check 'flow:bar-keeps-place-in-use' 'PASS' $detail
} else {
    Add-Check 'flow:bar-keeps-place-in-use' 'FAIL' $detail
}

return $script:Checks
