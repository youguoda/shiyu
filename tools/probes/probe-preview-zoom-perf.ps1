# probe-preview-zoom-perf.ps1 - wheel zoom / pan responsiveness of the pinned
# image preview (user report 2026-10-20: zoom jank, pan jank).
#
# The DEBUG command "preview-zoom-perf" synthesizes wheel bursts on two images
# (a runtime-generated 3840x2160 screenshot and the seeded 900x300), one pan
# drag on the large one, and a wind-down below fit. Repeat the exact burst
# with continuous frame observation enabled: subscribing to Rendering forces
# the WPF render loop even when nothing changes, distorting input queue times.
# Both raw series stay in the log and must meet the same limits. -LocalInput
# uses a separate debug command with in-window coordinates, never SetCursorPos.
# Per segment it reports:
#   - input-priority pings every 25 ms (UI-thread latency, MeasureStream style)
#   - Dispatcher.Hooks longest operation and busy share
#   - CompositionTarget.Rendering callback gaps (WPF cadence, not physical
#     display presentation times)
#
# Budgets follow the stream-jank precedent (probe-stream-jank.ps1): UI ops
# <= 150 ms max / 50 ms p95, frame gaps <= 150 ms max / 50 ms p95. A defect:*
# check FAILs when a budget breaks; the small-image one may legitimately pass
# (not reproduced - that is a finding too).
#
# ASCII only (see lib.ps1 header).

param([string]$Exe = '', [switch]$LocalInput, [switch]$Software, [switch]$QueueControl, [switch]$TraceWheel, [switch]$Mixed,
    [string]$MetricsFile = '', [string]$EnvironmentTag = 'local',
    [ValidateNotNullOrEmpty()][string]$ReplayLog)

. (Join-Path $PSScriptRoot 'lib.ps1')

if ($QueueControl -and -not $LocalInput) { throw 'Queue control requires -LocalInput' }
if ($TraceWheel -and (!$LocalInput -or $QueueControl)) { throw 'TraceWheel requires LocalInput without QueueControl' }
if ($Mixed -and (!$LocalInput -or $QueueControl)) { throw 'Mixed requires LocalInput without QueueControl' }
if ($ReplayLog -and (!$LocalInput -or $MetricsFile -or $Exe)) { throw 'replay is local and cannot create fresh metrics' }
if (!$ReplayLog -and !$Exe) { $Exe = Get-DefaultProbeExe }
Reset-Checks
$session = $null
if ($MetricsFile) {
    . (Join-Path $PSScriptRoot '..\benchmarks\metrics.ps1')
    $session = New-PerfSession $Exe $(if ($Software) { 'software' } else { 'default' }) $EnvironmentTag
}

function Write-WheelMetrics([string]$Missing = '') {
    if (!$session) { return }
    $inputMode = if ($TraceWheel) { 'trace' } elseif ($QueueControl) { 'control' } elseif ($LocalInput) { 'local' } else { 'desktop' }
    if ($Mixed) { $inputMode = "mixed-$inputMode" }
    $rows = @(foreach ($label in 'large','small','largeFrames','smallFrames') {
        foreach ($delta in 120,-120) {
            $ticks = if ($delta -gt 0) { 120 } else { 40 }
            $profile = "$inputMode-$label-$ticks"
            if ($Missing) {
                New-PerfMissing $session 'preview.wheel.p95' $profile $Missing
                New-PerfMissing $session 'preview.wheel.max' $profile $Missing
            } else {
                $w = Get-Line "wheel:${label}:$delta"
                $valid = $w.CountSent -eq $ticks -and @($raw -match "^wheel\|img=$label\|delta=$delta\|").Count -eq 1
                New-PerfPair $session 'preview.wheel' $profile $w.CountSent $w.P95 $w.Max $valid
            }
        }
    })
    Write-PerfRows $MetricsFile $rows
}

if (-not $LocalInput -and (Test-UserPresent)) {
    Add-Check 'flow:preview-zoom-perf' 'SKIP' 'user present - pan probe stood down'
    Write-WheelMetrics 'SKIP'
    return $script:Checks
}

$command = if ($LocalInput) { 'preview-zoom-local' } else { 'preview-zoom-perf' }
if ($ReplayLog) {
    $log = (Get-Item -LiteralPath $ReplayLog -ErrorAction Stop).FullName
    Write-Host 'REPLAY: checking an existing local log, no new measurement'
} else {
    $folder = if ($LocalInput) { "$command-$([guid]::NewGuid().ToString('N'))" } else { $command }
    $dataDir = Join-Path $env:TEMP "shiyu-probe-run\$folder"
    & (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null
    $log = Join-Path $dataDir "$command.log"
    Remove-Item $log -ErrorAction SilentlyContinue

    $intent = if ($TraceWheel) { 'wheel-trace' } elseif ($QueueControl) { 'queue-control' } else { '' }
    if ($Mixed) { $intent = if ($TraceWheel) { 'mixed-trace' } else { 'mixed' } }
    $p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd $command -Text $intent -ExtraEnv @{
        SHIYU_FAKE_BACKEND = '1'
        SHIYU_PROBE_CLIPBOARD = '0'
        SHIYU_SOFTWARE_RENDER = $(if ($Software) { '1' } else { '0' })
    }
    try {
        $deadline = (Get-Date).AddSeconds(150)
        while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
        while ((Get-Date) -lt $deadline -and -not $p.HasExited -and (Test-Path $log) -and (@(Select-String -Path $log -Pattern '^done').Count -eq 0)) {
            Start-Sleep -Milliseconds 500
        }
    } finally {
        if ($p) { Stop-ProbeApp $p }
    }
}

if (-not (Test-Path -LiteralPath $log -PathType Leaf) -or (Get-Item -LiteralPath $log).Length -eq 0) {
    Add-Check 'defect:preview-zoom-jank-large' 'FAIL' 'the command wrote no log within 150s'
    Add-Check 'defect:preview-pan-jank-large' 'FAIL' 'the command wrote no log within 150s'
    Add-Check 'defect:preview-zoom-jank-small' 'FAIL' 'the command wrote no log within 150s'
    Add-Check 'flow:preview-zoom-clamps' 'FAIL' 'the command wrote no log within 150s'
    Add-Check 'perf:preview-transform-ui-cost' 'FAIL' 'the command wrote no log within 150s'
    Write-WheelMetrics 'INCOMPLETE'
    return $script:Checks
}

$raw = @(Get-Content $log -Encoding UTF8)
$render = if ($Software) { 'SoftwareOnly' } else { 'Default' }
$ok = $raw[-1] -ceq 'done' -and @($raw -ceq 'done').Count -eq 1 -and -not ($raw -match '^error\|') -and
    @($raw -match '^mode=').Count -eq 1 -and $raw[0] -ceq "mode=$command|render=$render" -and
    ([bool]($raw -match '^trace\|') -eq [bool]$TraceWheel) -and ([bool]($raw -match '^control\|') -eq [bool]$QueueControl) -and
    ([bool]($raw -match '^mix\|') -eq [bool]$Mixed) -and ($TraceWheel -or !($raw -match '^work\|'))
Add-Check 'flow:preview-timing-complete' $(if ($ok) { 'PASS' } else { 'FAIL' }) "mode=$command render=$render raw=$log"
if ($Mixed) {
    $records = @($raw -cmatch '^mix\|')
    $round = 0
    $valid = $ok -and $records.Count -eq 8
    foreach ($label in 'large','small','largeFrames','smallFrames') {
        foreach ($delta in 120,-120) {
            $ticks = if ($delta -gt 0) { '2,42,82' } else { '2,15,28' }
            $entries = 18 + 3 * ($round + 1)
            $expected = "mix|img=$label|delta=$delta|ticks=$ticks|entries=$entries|order=True|refreshed=True|pinned=True"
            if ($round -ge $records.Count -or $records[$round] -cne $expected) { $valid = $false }
            $round++
        }
    }
    $detail = if ($valid) { '8 text/image/file sequences recorded in order; refreshed rows and same pinned image' }
              else { "incomplete or inconsistent mixed load: $log" }
    Add-Check 'flow:preview-mixed-copies' $(if ($valid) { 'PASS' } else { 'FAIL' }) $detail
}
if ($TraceWheel) {
    . (Join-Path $PSScriptRoot 'wheel-timeline.ps1')
    try {
        $timeline = @(Read-WheelTimeline $raw -RequireWork:(!$ReplayLog))
        foreach ($segment in $timeline) {
            Write-Host ("  trace {0}/{1} late={2} inResize={3} afterEdge={4} other={5} withFrame={6} maxOverlapMs={7} maxHandlerMs={8} firstAfter={9}" -f
                $segment.image,$segment.delta,$segment.late,$segment.duringResize,$segment.afterEdge,$segment.other,
                $segment.lateWithFrame,$segment.maxOverlapMs,$segment.maxHandlerMs,$segment.firstAfterEdge)
            if ($segment.tracked) {
                Write-Host ("  work {0}/{1} tracked={2} late={3} busyMajority={4} renderMajority={5} maxRenderMs={6} maxOutsideMs={7}" -f
                    $segment.image,$segment.delta,$segment.tracked,$segment.late,$segment.lateBusy,$segment.lateRender,
                    $segment.maxRenderMs,$segment.maxOutsideMs)
            }
        }
        Add-Check 'flow:preview-wheel-trace' 'PASS' "640 ordered wheel events and matching statistics; raw=$log"
    } catch {
        Add-Check 'flow:preview-wheel-trace' 'FAIL' "invalid timeline: $($_.Exception.Message); raw=$log"
    }
}
$lines = @{}
foreach ($line in $raw) {
    if ($line -match '^wheel\|img=(\w+)\|delta=(-?120)\|count=(\d+)\|maxMs=([\d.]+)\|p95Ms=([\d.]+)$') {
        $lines["wheel:$($Matches[1]):$($Matches[2])"] = @{
            CountSent = [int]$Matches[3]; Max = $Matches[4]; P95 = $Matches[5]
        }
    }
    if ($line -match '^(zoom|pan|panMoved|wind|windcost|anchor|control|clamps|sharp|actual|window)\|img=(\w+)\|(.*)$') {
        $key = "$($Matches[1]):$($Matches[2])"
        $fields = @{}
        $valid = !$lines.ContainsKey($key)
        foreach ($pair in $Matches[3].Split('|')) {
            $kv = $pair.Split('=', 2)
            if ($kv.Count -ne 2 -or $fields.ContainsKey($kv[0])) { $valid = $false; break }
            $fields[$kv[0]] = $kv[1]
        }
        $lines[$key] = if ($valid) { $fields } else { @{} }
    }
}

function Get-Line([string]$Key) {
    if ($lines.ContainsKey($Key)) { return $lines[$Key] }
    return @{}
}

function Field($Step, [string]$Key, [string]$Fallback) {
    if ($null -ne $Step -and $Step.ContainsKey($Key)) { return [string]$Step[$Key] }
    return $Fallback
}

function ConvertTo-InvariantDouble([string]$Text) {
    $value = 0.0
    if ([double]::TryParse($Text, [System.Globalization.NumberStyles]::Float,
        [System.Globalization.CultureInfo]::InvariantCulture, [ref]$value) -and
        -not [double]::IsNaN($value) -and -not [double]::IsInfinity($value)) { return $value }
    return -1.0
}

function Get-Segment([string]$Key) {
    $inputRun = Get-Line $Key
    $frameRun = Get-Line "${Key}Frames"
    if (-not $inputRun.Count -or -not $frameRun.Count) { return @{} }
    $segment = $inputRun.Clone()
    foreach ($field in 'gapMaxMs', 'gapP95Ms') { $segment[$field] = $frameRun[$field] }
    $segment['frameLongestMs'] = $frameRun['longestOpMs']
    $segment['observedInputMaxMs'] = $frameRun['inputMaxMs']
    $segment['observedInputP95Ms'] = $frameRun['inputP95Ms']
    $segment['observedPings'] = $frameRun['pings']
    $segment['observedFrames'] = $frameRun['frames']
    return $segment
}

# Both runs must meet their budgets; -1 (missing) counts as broken data.
function Test-Bounds($Step) {
    if ($null -eq $Step -or $Step.Count -eq 0) { return $false }
    foreach ($name in 'pings','observedPings','observedFrames') {
        if ((Field $Step $name '') -notmatch '^[1-9]\d*$') { return $false }
    }
    foreach ($name in @('inputMaxMs', 'observedInputMaxMs', 'longestOpMs', 'frameLongestMs', 'gapMaxMs')) {
        $value = ConvertTo-InvariantDouble (Field $Step $name '-1')
        if (($value -lt 0) -or ($value -gt 150)) { return $false }
    }
    foreach ($name in @('inputP95Ms', 'observedInputP95Ms', 'gapP95Ms')) {
        $value = ConvertTo-InvariantDouble (Field $Step $name '-1')
        if (($value -lt 0) -or ($value -gt 50)) { return $false }
    }
    return $true
}

function Describe($Step) {
    if ($null -eq $Step -or $Step.Count -eq 0) { return 'no segment line' }
    if ((Field $Step 'cursor' '') -eq 'False') { return 'could not position the pointer on the test window' }
    return "input run: max=$(Field $Step 'inputMaxMs' '?') P95=$(Field $Step 'inputP95Ms' '?') longestOp=$(Field $Step 'longestOpMs' '?'); frame run: gapMax=$(Field $Step 'gapMaxMs' '?') gapP95=$(Field $Step 'gapP95Ms' '?') longestOp=$(Field $Step 'frameLongestMs' '?') inputMax=$(Field $Step 'observedInputMaxMs' '?') inputP95=$(Field $Step 'observedInputP95Ms' '?')"
}

if ($LocalInput) {
    $anchor = Get-Line 'anchor:local'
    $cross = ConvertTo-InvariantDouble (Field $anchor 'crossing' '-1')
    $drift = ConvertTo-InvariantDouble (Field $anchor 'drift' '-1')
    $shrink = ConvertTo-InvariantDouble (Field $anchor 'shrinkDrift' '-1')
    $peak = ConvertTo-InvariantDouble (Field $anchor 'peak' '-1')
    $steps = Field $anchor 'steps' ''
    $ok = (Field $anchor 'moved' '') -eq 'True' -and (Field $anchor 'settled' '') -eq 'True' -and
        $cross -ge 0 -and $cross -le 2 -and $drift -ge 0 -and $drift -le 2 -and $shrink -ge 0 -and $shrink -le 2
    $status = if (!$ok) { 'FAIL' }
              elseif ($ReplayLog -and !$anchor.ContainsKey('peak') -and !$anchor.ContainsKey('steps')) { 'SKIP' }
              elseif ($steps -match '^[89]$' -and $peak -ge $cross -and $peak -ge $drift -and $peak -le 2) { 'PASS' }
              else { 'FAIL' }
    Add-Check 'flow:preview-local-anchor' $status "steps=$steps peak=$peak DIP; crossing=$cross DIP; after pan: zoom=$drift DIP, return=$shrink DIP"
}

if ($QueueControl) {
    foreach ($label in 'large','small','largeFrames','smallFrames') {
        $pair = Get-Line "control:$label"
        $ok = $pair.stable -eq 'True' -and @($raw -match "^control\|img=$label\|").Count -eq 1
        foreach ($arm in 'idle','limit') {
            $p95 = ConvertTo-InvariantDouble (Field $pair "${arm}P95" '-1')
            $max = ConvertTo-InvariantDouble (Field $pair "${arm}Max" '-1')
            $ok = $ok -and (Field $pair "${arm}Count" '') -eq '120' -and
                $p95 -ge 0 -and $p95 -le 50 -and $max -ge $p95 -and $max -le 150
        }
        Add-Check "perf:queue-$label" $(if ($ok) { 'PASS' } else { 'FAIL' }) "stable=$($pair.stable) idle P95/max=$($pair.idleP95)/$($pair.idleMax) limit P95/max=$($pair.limitP95)/$($pair.limitMax)"
    }
}

$zoomLarge = Get-Segment 'zoom:large'
$panLarge = Get-Segment 'pan:large'
$zoomSmall = Get-Segment 'zoom:small'

$ok = Test-Bounds $zoomLarge
Add-Check 'defect:preview-zoom-jank-large' $(if ($ok) { 'PASS' } else { 'FAIL' }) "3840x2160 zoom budgets: $(Describe $zoomLarge)"

$move = Get-Line 'panMoved:large'
$ok = (Test-Bounds $panLarge) -and ((Field $move 'ok' '?') -eq 'True') -and ((Field (Get-Line 'panMoved:largeFrames') 'ok' '?') -eq 'True')
Add-Check 'defect:preview-pan-jank-large' $(if ($ok) { 'PASS' } else { 'FAIL' }) "3840x2160 pan $(Field $move 'start' '?') -> $(Field $move 'end' '?'): $(Describe $panLarge)"

$ok = Test-Bounds $zoomSmall
Add-Check 'defect:preview-zoom-jank-small' $(if ($ok) { 'PASS' } else { 'FAIL' }) "900x300 zoom budgets: $(Describe $zoomSmall)"

# In addition to independent pings, require the complete input stream and measure
# queueing of the actual wheel events. No dropped ticks or waiting on a previous tick.
foreach ($size in 'large', 'small') {
    $wind = Get-Segment "wind:$size"
    $ok = Test-Bounds $wind
    Add-Check "perf:preview-zoom-out-$size" $(if ($ok) { 'PASS' } else { 'FAIL' }) (Describe $wind)
    $ok = $true
    $settled = foreach ($label in $size,"${size}Frames") {
        $final = Get-Line "windcost:$label"
        $displayed = ConvertTo-InvariantDouble (Field $final 'displayLong' '-1')
        $expected = ConvertTo-InvariantDouble (Field $final 'expectedLong' '-1')
        $ok = $ok -and $expected -gt 0 -and [math]::Abs($displayed - $expected) -le 2 -and $final.overflow -eq '1.00000'
        "${label}: $displayed px (expected $expected), scale=$($final.overflow), layouts=$($final.n)"
    }
    Add-Check "flow:preview-zoom-settled-$size" $(if ($ok) { 'PASS' } else { 'FAIL' }) ($settled -join '; ')
    foreach ($delta in 120, -120) {
        $ticks = if ($delta -gt 0) { 120 } else { 40 }
        $wheel = Get-Line "wheel:${size}:$delta"
        $frameWheel = Get-Line "wheel:${size}Frames:$delta"
        $max = ConvertTo-InvariantDouble (Field $wheel 'Max' '-1')
        $p95 = ConvertTo-InvariantDouble (Field $wheel 'P95' '-1')
        $observedMax = ConvertTo-InvariantDouble (Field $frameWheel 'Max' '-1')
        $observedP95 = ConvertTo-InvariantDouble (Field $frameWheel 'P95' '-1')
        $ok = ($wheel.CountSent -eq $ticks) -and ($frameWheel.CountSent -eq $ticks) -and
            @($raw -match "^wheel\|img=$size\|delta=$delta\|").Count -eq 1 -and
            @($raw -match "^wheel\|img=${size}Frames\|delta=$delta\|").Count -eq 1 -and
            ($max -ge 0) -and ($max -le 150) -and ($p95 -ge 0) -and ($p95 -le 50) -and
            ($p95 -le $max) -and ($observedP95 -le $observedMax) -and
            ($observedMax -ge 0) -and ($observedMax -le 150) -and ($observedP95 -ge 0) -and ($observedP95 -le 50)
        Add-Check "perf:preview-wheel-$size-$ticks" $(if ($ok) { 'PASS' } else { 'FAIL' }) "delta=$delta, input ticks=$($wheel.CountSent)/$ticks, frames ticks=$($frameWheel.CountSent)/$ticks, queue max=$max ms, P95=$p95 ms; with observer max=$observedMax ms, P95=$observedP95 ms"
    }
}

function Window-Area([string]$value) {
    if ($value -notmatch '^(\d+(?:\.\d+)?)x(\d+(?:\.\d+)?)$') { return -1 }
    return [double]$Matches[1] * [double]$Matches[2]
}

# A fast pass only counts if it actually presented the requested image.
# Check both image sizes, with and without continuous frame callbacks.
$geometry = foreach ($label in 'large','small','largeFrames','smallFrames') {
    $large = $label.StartsWith('large')
    $w,$h = if ($large) { 3840,2160 } else { 900,300 }
    $clamps = Get-Line "clamps:$label"
    $sharp = Get-Line "sharp:$label"
    $actual = Get-Line "actual:$label"
    $win = Get-Line "window:$label"
    $up = ConvertTo-InvariantDouble $clamps.scaleAfterUp
    $down = ConvertTo-InvariantDouble $clamps.scaleAfterDown
    $expected = ConvertTo-InvariantDouble $actual.expected
    $scale = ConvertTo-InvariantDouble $actual.scale
    $px = ConvertTo-InvariantDouble $actual.pixelsX
    $py = ConvertTo-InvariantDouble $actual.pixelsY
    $fitArea = Window-Area $win.fit
    $upArea = Window-Area $win.up
    $downArea = Window-Area $win.down
    $overflow = ConvertTo-InvariantDouble $win.upOverflow
    [ordered]@{
        'zoom-clamps' = [Math]::Abs($up - 8) -le .001 -and $down -gt 0 -and $down -lt 1 -and $clamps.origin -ceq '0.000;0.000'
        'zoom-sharp' = $sharp.cardPx -ceq "${w}x$h" -and $sharp.zoomPx -ceq $sharp.cardPx -and
            $sharp.fitPx -cmatch '^[1-9]\d*x[1-9]\d*$' -and (!$large -or $sharp.fitPx -cne $sharp.cardPx)
        'dblclick-actual-size' = $actual.square -ceq 'True' -and $actual.squareWindow -ceq '112.0x112.0' -and
            $actual.stillSquare -ceq 'False' -and $expected -ge 1 -and (!$large -or $expected -gt 1.01) -and
            [Math]::Abs($scale - $expected) -le .01
        'screen-pixels' = [Math]::Abs($px - $w) -le 2 -and [Math]::Abs($py - $h) -le 2
        'window-follows-zoom' = $upArea -gt $fitArea -and $fitArea -gt $downArea -and $downArea -gt 0 -and
            $overflow -ge 1 -and (!$large -or $overflow -gt 1)
        label = $label
        detail = "${label}: ${px}x$py px, source=$($sharp.zoomPx), square=$($actual.squareWindow), scale=$scale/$expected, bounds=$up/$down, origin=$($clamps.origin), window=$($win.fit) -> $($win.up) -> $($win.down)"
    }
}
foreach ($test in 'zoom-clamps','zoom-sharp','dblclick-actual-size','screen-pixels','window-follows-zoom') {
    $bad = @($geometry | Where-Object { !$_[$test] })
    $detail = if ($bad.Count) { ($bad | ForEach-Object { $_.detail }) -join '; ' }
        else { '3840x2160 and 900x300, both input and frame runs' }
    Add-Check "flow:preview-$test" $(if ($bad.Count) { 'FAIL' } else { 'PASS' }) $detail
}

$longest = ConvertTo-InvariantDouble (Field $zoomLarge 'longestOpMs' '-1')
$ok = ($longest -ge 0) -and ($longest -le 150)
Add-Check 'perf:preview-transform-ui-cost' $(if ($ok) { 'PASS' } else { 'FAIL' }) "zoom transform stays off the UI thread budget: longestOpMs=$longest"

if (@($script:Checks | Where-Object { $_.Check -like 'flow:*' -and $_.Status -ne 'PASS' }).Count) {
    Write-WheelMetrics 'INCOMPLETE'
} else { Write-WheelMetrics }
return $script:Checks
