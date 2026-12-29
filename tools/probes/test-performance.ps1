# Offline regression gates for the real PS 5.1 readers. Replace the app with
# a completed fake process, never open windows, touch the network or use user data.
$ErrorActionPreference = 'Stop'
$previousTemp = $env:TEMP
$root = Join-Path $previousTemp ('shiyu-perf-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
try {
    $env:TEMP = $root
    Copy-Item (Join-Path $PSScriptRoot 'resource-samples.ps1') $root
    Copy-Item (Join-Path $PSScriptRoot 'wheel-timeline.ps1') $root
    foreach ($name in 'probe-soak.ps1', 'probe-bigdata.ps1', 'measure-hot-summon.ps1', 'probe-preview-zoom-perf.ps1', 'probe-stream-jank.ps1', 'probe-bar-dock-start.ps1', 'probe-window-resize.ps1') {
        Copy-Item (Join-Path $PSScriptRoot $name) $root
    }
    @'
param($DataDir,$AppBin)
New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
'{}' | Set-Content (Join-Path $DataDir 'settings.json') -Encoding ASCII
'@ | Set-Content (Join-Path $root 'seed.ps1') -Encoding ASCII
    @'
function Reset-Checks { $script:Checks = @() }
function Test-UserPresent { return $false }
function Get-ProbeBuild($Exe,$Render) { 'Debug-0000000000000000' }
function Add-Check($name,$status,$detail) {
    $script:Checks += [pscustomobject]@{ Check=$name; Status=$status; Detail=$detail }
}
function Start-ProbeApp {
    param($Exe,$DataDir,$Cmd,$Text,$ExtraEnv,$Item)
    New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
    if ($DataDir -like '*bar-dock-start-away') {
        'start|visible=False','done' | Set-Content (Join-Path $DataDir "$Cmd.log") -Encoding ASCII
    } else {
        $fixture | Set-Content (Join-Path $DataDir "$Cmd.log") -Encoding ASCII
    }
    if ($Cmd -eq 'soak') {
        New-Item -ItemType Directory -Path (Join-Path $DataDir 'logs') -Force | Out-Null
        '2026-12-13T00:00:00.000+08:00 info RetentionSwept removed=0' |
            Set-Content (Join-Path $DataDir 'logs\shiyu-20261213.log') -Encoding ASCII
    }
    [pscustomobject]@{ HasExited=$true; ExitCode=0 }
}
function Stop-ProbeApp($p) {}
function Read-ProbeLog([string]$Path) {
    $lines = @{}
    if (-not (Test-Path $Path)) { return $lines }
    foreach ($line in Get-Content $Path -Encoding UTF8) {
        if ($line -match '^(\w+)\|(.*)$') {
            $fields = @{}
            foreach ($pair in $Matches[2].Split('|')) {
                $kv = $pair.Split('=', 2)
                if ($kv.Count -eq 2) { $fields[$kv[0]] = $kv[1] }
            }
            $lines[$Matches[1]] = $fields
        }
    }
    return $lines
}
'@ | Set-Content (Join-Path $root 'lib.ps1') -Encoding ASCII

    function Assert-Probe([string]$Name, [string]$Command, [string[]]$Fixture, [string]$Check, [string]$Status, [hashtable]$Options = @{}) {
        $rows = @(& (Join-Path $root "probe-$Command.ps1") -Exe (Join-Path $root 'dummy.exe') @Options)
        $found = @($rows | Where-Object { $_.Check -eq $Check })
        if ($found.Count -ne 1 -or $found[0].Status -ne $Status -or [string]::IsNullOrWhiteSpace($found[0].Detail)) {
            throw "$Name expected $Check $Status, got $($found.Status): $($found.Detail)"
        }
        Write-Host "PASS $Name"
    }
    $panel = 'panel|before=420x175|during=540x435|after=540x175|savedWidth=540|savedMax=435'
    $reverse = 'reverse|before=440x120|during=540x360|after=540x120|maxHeight=360|savedWidth=540|savedMax=360'
    $bar = 'bar|before=384x620|during=484x540|after=484x540|savedWidth=484|savedHeight=540'
    $gate = 'flow:resize-reverse'
    Assert-Probe 'resize has valid geometry' window-resize @($panel,$reverse,$bar,'done') $gate PASS
    Assert-Probe 'missing window retains its diagnosis' window-resize @($panel,'reverse|missing',$bar,'done') $gate FAIL
    Assert-Probe 'interrupted resize' window-resize @($panel,$reverse,$bar) $gate FAIL
    Assert-Probe 'duplicate resize' window-resize @($panel,$reverse,$reverse,$bar,'done') $gate FAIL
    Assert-Probe 'wrong saved height' window-resize @($panel,$reverse.Replace('savedMax=360','savedMax=240'),$bar,'done') $gate FAIL
    $strip = 'start|visible=True|strip=3|active=False'
    $blocked = 'dispatch|blocked=True|expanded=False|sliding=False'
    $still = 'starthover|expanded=False|sliding=False|unchanged=True'
    $normal = 'dispatch|blocked=False|expanded=True|sliding=True'
    $landed = 'starthover|expanded=True|sliding=False|pixelTop=-120|workTop=-120'
    $guard = 'flow:bar-dock-start-fullscreen'
    $hover = 'flow:bar-dock-start-hover'
    Assert-Probe 'blocked strip stayed put' bar-dock-start @($strip,$blocked,$still,'done') $guard PASS
    Assert-Probe 'blocked is not an ordinary hover' bar-dock-start @($strip,$blocked,$still,'done') $hover SKIP
    Assert-Probe 'unexpected motion behind overlay' bar-dock-start @($strip,$blocked,$landed,'done') $guard FAIL
    Assert-Probe 'negative work area' bar-dock-start @($strip,$normal,$landed,'done') $hover PASS
    Assert-Probe 'normal hover never expanded' bar-dock-start @($strip,$normal,$still,'done') $hover FAIL
    Assert-Probe 'missing dispatch evidence' bar-dock-start @($strip,$landed,'done') $hover FAIL
    Assert-Probe 'ordinary hover off by one' bar-dock-start @($strip,$normal,$landed.Replace('pixelTop=-120','pixelTop=-119'),'done') $hover FAIL
    $run = @('soak|load=mixed|render=default|minutes=5')
    foreach ($i in 0..9) {
        $run += "sample|index=$i|ms=$($i*30000)|ws=83886080|priv=94371840|gc=20971520|cpuMs=200|handles=100|threads=10|gdi=17|user=6|entries=$(17 + 6 * $i)|text=0|image=0|files=0"
    }
    $last = 'sample|index=10|ms=300000|ws=92274688|priv=94371840|gc=20971520|cpuMs=300|handles=105|threads=10|gdi=17|user=6|entries=80|text=0|image=0|files=0'
    Assert-Probe 'history alone is not a mixed workload' soak ($run + $last + 'done') 'flow:soak-completes' FAIL
    foreach ($i in 0..9) {
        $run[$i+1] += "|previews=$([math]::Floor(6*$i/5))|translations=$([math]::Floor(6*$i/25))"
    }
    $last += '|previews=12|translations=2'
    Assert-Probe 'complete samples' soak ($run + $last + 'done') 'flow:soak-completes' PASS
    Assert-Probe 'missing preview cycles' soak ($run + $last.Replace('previews=12','previews=11') + 'done') 'flow:soak-completes' FAIL
    Assert-Probe 'missing translation rows' soak ($run + $last.Replace('translations=2','translations=1') + 'done') 'flow:soak-completes' FAIL
    Assert-Probe 'exception followed by done' soak ($run + 'error|type=IOException' + 'done') 'flow:soak-completes' FAIL
    Assert-Probe 'missing final marker' soak ($run + $last) 'flow:soak-completes' FAIL
    Assert-Probe 'duration too short' soak ($run + $last.Replace('ms=300000','ms=299999') + 'done') 'flow:soak-completes' FAIL
    Assert-Probe 'missing middle samples' soak @($run[0],$last,'done') 'flow:soak-completes' FAIL
    Assert-Probe 'missing mixed load' soak ($run + $last.Replace('entries=80','entries=71') + 'done') 'flow:soak-completes' FAIL
    Assert-Probe 'stale CPU sample' soak ($run + $last.Replace('cpuMs=300','cpuMs=100') + 'done') 'flow:soak-completes' FAIL
    Assert-Probe 'stale cycle marker' soak (($run -replace 'index=2','index=1') + $last + 'done') 'flow:soak-completes' FAIL
    Assert-Probe 'zero handles' soak (($run -replace 'handles=100','handles=0') + $last + 'done') 'flow:soak-completes' FAIL
    Assert-Probe 'seed size mismatch' soak (($run -replace 'entries=17','entries=16') + $last + 'done') 'flow:soak-completes' FAIL
    Assert-Probe 'memory growth' soak ($run + $last.Replace('ws=92274688','ws=162529280') + 'done') 'perf:soak-workingset' FAIL
    $idle = @(($run + $last + 'done') -replace 'load=mixed','load=idle' -replace 'entries=\d+','entries=17' -replace '\|previews=.*','')
    Assert-Probe 'short idle does not certify the one hour limit' soak $idle 'perf:soak-idle-hour' SKIP @{ Idle=$true }

    $big = @('seed|count=20000|ms=1000','focus=wpf')
    foreach ($i in 1..3) { $big += "summon|run=$i|ms=90.0" }
    foreach ($i in 1..4) { $big += 'search|hits=1|ms=10.0' }
    $sweep = 'retention|ms=300.0|count=3128|expected=3128|intact=True'
    Assert-Probe 'all expected survivors' bigdata ($big + $sweep + 'done') 'perf:bigdata-retention' PASS
    Assert-Probe 'early cutoff' bigdata ($big + $sweep.Replace('count=3128','count=15999') + 'done') 'perf:bigdata-retention' FAIL
    Assert-Probe 'right count wrong ids' bigdata ($big + $sweep.Replace('True','False') + 'done') 'perf:bigdata-retention' FAIL
    Assert-Probe 'over ten seconds' bigdata ($big + $sweep.Replace('300.0','10000.1') + 'done') 'perf:bigdata-retention' FAIL

    $zoom = 'zoom|img=large|pings=30|inputMaxMs=100|inputP95Ms=42|longestOpMs=25|frames=0|gapMaxMs=-1|gapP95Ms=-1'
    $frame = 'zoom|img=largeFrames|pings=30|inputMaxMs=132|inputP95Ms=48|longestOpMs=26|frames=80|gapMaxMs=78|gapP95Ms=30'
    $gate = 'defect:preview-zoom-jank-large'
    Assert-Probe 'both input series within budget' preview-zoom-perf @($zoom,$frame,'done') $gate PASS
    Assert-Probe 'observed input P95' preview-zoom-perf @($zoom,$frame.Replace('=48|','=50.1|'),'done') $gate FAIL
    Assert-Probe 'observed input max' preview-zoom-perf @($zoom,$frame.Replace('=132|','=150.1|'),'done') $gate FAIL
    Assert-Probe 'missing frame samples' preview-zoom-perf @($zoom,$frame.Replace('frames=80','frames=0'),'done') $gate FAIL
    Assert-Probe 'missing pings' preview-zoom-perf @($zoom.Replace('pings=30','pings=0'),$frame,'done') $gate FAIL
    $wheel = 'wheel|img=small|delta=-120|count=40|maxMs=96|p95Ms=38.6'
    $observed = $wheel.Replace('small','smallFrames')
    $gate = 'perf:preview-wheel-small-40'
    Assert-Probe 'both wheel series' preview-zoom-perf @($wheel,$observed,'done') $gate PASS
    Assert-Probe 'observed wheel P95' preview-zoom-perf @($wheel,$observed.Replace('38.6','51.0'),'done') $gate FAIL
    Assert-Probe 'observed wheel max' preview-zoom-perf @($wheel,$observed.Replace('96','151'),'done') $gate FAIL
    Assert-Probe 'lost wheel tick' preview-zoom-perf @($wheel,$observed.Replace('count=40','count=39'),'done') $gate FAIL
    Assert-Probe 'duplicate wheel pass' preview-zoom-perf @($wheel,$wheel,$observed,'done') $gate FAIL
    Assert-Probe 'wheel P95 exceeds maximum' preview-zoom-perf @($wheel,$observed.Replace('maxMs=96','maxMs=1'),'done') $gate FAIL
    $local = @{ LocalInput = $true }
    $mode = 'mode=preview-zoom-local|render=Default'
    $gate = 'flow:preview-timing-complete'
    Assert-Probe 'local timing mode' preview-zoom-perf @($mode,'done') $gate PASS $local
    Assert-Probe 'wrong input mode' preview-zoom-perf @($mode.Replace('-local','-perf'),'done') $gate FAIL $local
    Assert-Probe 'failed timing run' preview-zoom-perf @($mode,'error|type=IOException','done') $gate FAIL $local
    $mixedMode = @{ LocalInput=$true; Mixed=$true }
    $mixed = @($mode)
    $round = 0
    foreach ($label in 'large','small','largeFrames','smallFrames') {
        foreach ($delta in 120,-120) {
            $round++
            $ticks = if ($delta -gt 0) { '2,42,82' } else { '2,15,28' }
            $mixed += "mix|img=$label|delta=$delta|ticks=$ticks|entries=$(18+3*$round)|order=True|refreshed=True|pinned=True"
        }
    }
    $mixed += 'done'
    Assert-Probe 'mixed copies not plain timing' preview-zoom-perf $mixed $gate FAIL $local
    Assert-Probe 'plain timing not mixed copies' preview-zoom-perf @($mode,'done') $gate FAIL $mixedMode
    $gate = 'flow:preview-mixed-copies'
    Assert-Probe 'all eight bursts received three copies each' preview-zoom-perf $mixed $gate PASS $mixedMode
    Assert-Probe 'mixed workload missed a row' preview-zoom-perf ($mixed -replace 'entries=30','entries=29') $gate FAIL $mixedMode
    Assert-Probe 'misordered history' preview-zoom-perf ($mixed -replace 'order=True','order=False') $gate FAIL $mixedMode
    Assert-Probe 'no bar refresh' preview-zoom-perf ($mixed -replace 'refreshed=True','refreshed=False') $gate FAIL $mixedMode
    Assert-Probe 'lost preview owner' preview-zoom-perf ($mixed -replace 'pinned=True','pinned=False') $gate FAIL $mixedMode
    Assert-Probe 'copies arrived after burst' preview-zoom-perf ($mixed -replace '2,15,28','2,15,40') $gate FAIL $mixedMode
    Assert-Probe 'repeated a mixed burst' preview-zoom-perf (@($mixed[0],$mixed[1])+$mixed[1..9]) $gate FAIL $mixedMode
    $anchor = 'anchor|img=local|moved=True|settled=True|crossing=1.9|drift=0.063|shrinkDrift=0.376|steps=8|peak=1.9'
    $gate = 'flow:preview-local-anchor'
    Assert-Probe 'all anchor checks' preview-zoom-perf @($mode,$anchor,'done') $gate PASS $local
    Assert-Probe 'screen clamp displaced anchor' preview-zoom-perf @($mode,$anchor.Replace('1.9','7.964'),'done') $gate FAIL $local
    Assert-Probe 'pan unavailable' preview-zoom-perf @($mode,$anchor.Replace('moved=True','moved=False'),'done') $gate FAIL $local
    Assert-Probe 'nonfinite drift' preview-zoom-perf @($mode,$anchor.Replace('0.063','NaN'),'done') $gate FAIL $local
    Assert-Probe 'later step moved despite early crossing' preview-zoom-perf @($mode,$anchor.Replace('peak=1.9','peak=37.2'),'done') $gate FAIL $local
    Assert-Probe 'missing anchor step' preview-zoom-perf @($mode,$anchor.Replace('steps=8','steps=7'),'done') $gate FAIL $local
    $control = @{ LocalInput = $true; QueueControl = $true }
    $gate = 'perf:queue-smallFrames'
    $pair = 'control|img=smallFrames|stable=True|idleCount=120|idleP95=42.1|idleMax=92.0|limitCount=120|limitP95=49.0|limitMax=99.0'
    Assert-Probe 'same-size queue pair' preview-zoom-perf @($mode,$pair,'done') $gate PASS $control
    Assert-Probe 'control over budget' preview-zoom-perf @($mode,$pair.Replace('42.1','50.2'),'done') $gate FAIL $control
    Assert-Probe 'clamped input over budget' preview-zoom-perf @($mode,$pair.Replace('99.0','155.0'),'done') $gate FAIL $control
    Assert-Probe 'control geometry changed' preview-zoom-perf @($mode,$pair.Replace('True','False'),'done') $gate FAIL $control
    Assert-Probe 'control missing' preview-zoom-perf @($mode,'done') $gate FAIL $control

    # Tick 1 precedes the first resize; only the first late wait overlaps
    # resizing. Tick 4 was posted before the edge but handled after it.
    $events = @('1,84,85,86','2,100,160,161','3,116,166,167','4,132,192,193','5,148,209,210')
    $events += @(6..40 | ForEach-Object {
        $post = 68 + 16 * $_
        $start = [Math]::Max(210, $post + 1)
        "$_,$post,$start,$start"
    })
    $trace = 'trace|img=smallFrames|delta=-120|freq=1000|edge=140|stop=900|resize=95,115,800,400;120,130,600,300|frames=125,166,209|events=' + ($events -join ';')
    $summary = 'wheel|img=smallFrames|delta=-120|count=40|maxMs=61.000|p95Ms=60.000'
    . (Join-Path $PSScriptRoot 'wheel-timeline.ps1')
    $stats = Read-WheelSegment $trace $summary
    if ($stats.late -ne 3 -or $stats.afterEdge -ne 1 -or $stats.duringResize -ne 1 -or
        $stats.other -ne 1 -or $stats.maxOverlapMs -ne 25 -or $stats.maxHandlerMs -ne 1 -or
        $stats.firstAfterEdge -ne 5 -or $stats.lateWithFrame -ne 3) { throw 'incorrect wheel attribution' }
    Write-Host 'PASS distinguish pending work, resizing and settled waits'
    # A wait can span several dispatcher operations, or be almost entirely
    # outside them. Resize is a separate, possibly overlapping observation.
    $ops = @('85,86,5','95,130,4','131,152,7','160,161,5','166,167,5','192,193,5','209,210,5')
    $ops += @(6..40 | ForEach-Object {
        $start = [Math]::Max(210, 69 + 16 * $_)
        "$start,$start,5"
    })
    $work = 'work|img=smallFrames|delta=-120|freq=1000|ops=' + ($ops -join ';')
    $details = Read-WheelSegment $trace $summary $work
    if ($details.tracked -ne 40 -or $details.lateBusy -ne 1 -or $details.lateRender -ne 0 -or
        $details.maxRenderMs -ne 21 -or $details.maxOutsideMs -ne 54) { throw 'wrong dispatcher intersections' }
    Write-Host 'PASS per-wheel foreground work vs uncovered waiting'
    function Reject-Work([string]$name, [string]$line) {
        $rejected = $false
        try { Read-WheelSegment $trace $summary $line | Out-Null } catch { $rejected = $true }
        if (!$rejected) { throw "FAIL $name" }
        Write-Host "PASS $name"
    }
    Reject-Work 'uncovered handler' $work.Replace('160,161,5;','')
    Reject-Work 'wrong dispatch priority' $work.Replace('160,161,5','160,161,7')
    Reject-Work 'overlapping outer operations' $work.Replace('131,152','129,152')
    Reject-Work 'negative operation span' $work.Replace('131,152','153,152')
    Reject-Work 'unknown priority' $work.Replace('131,152,7','131,152,18')
    Reject-Work 'wrong clock' $work.Replace('freq=1000','freq=123')
    Reject-Work 'work after segment' ($work+';900,901,5')
    Reject-Work 'work for different segment' $work.Replace('smallFrames','small')
    function Reject-Trace([string]$name, [string]$line, [string]$reported = $summary) {
        $rejected = $false
        try { Read-WheelSegment $line $reported | Out-Null } catch { $rejected = $true }
        if (!$rejected) { throw "FAIL $name" }
        Write-Host "PASS $name"
    }
    Reject-Trace 'missing wheel tick' ($trace -replace ';40,[^;]+$','')
    Reject-Trace 'wheel order changed' $trace.Replace(';3,116',';2,116')
    Reject-Trace 'handler before enqueue' $trace.Replace('100,160','161,160')
    Reject-Trace 'handler end before start' $trace.Replace('100,160,161','100,160,159')
    Reject-Trace 'non-monotonic posts' $trace.Replace('3,116','3,99')
    Reject-Trace 'resize before input' $trace.Replace('resize=95','resize=82')
    Reject-Trace 'overlapping resize intervals' $trace.Replace(';120,130',';101,130')
    Reject-Trace 'resize past settled limit' $trace.Replace('edge=140','edge=127')
    Reject-Trace 'missing settled time' $trace.Replace('edge=140','edge=0')
    Reject-Trace 'missing clock resolution' $trace.Replace('freq=1000','freq=0')
    Reject-Trace 'missing frame observations' $trace.Replace('125,166,209','')
    Reject-Trace 'mismatched wheel summary' $trace $summary.Replace('61.000','59.000')
    Reject-Trace 'wrong percentile index' $trace $summary.Replace('60.000','50.000')
    Reject-Trace 'wrong series' $trace $summary.Replace('smallFrames','largeFrames')

    $traced = @{ LocalInput=$true; TraceWheel=$true }
    $series = @($mode)
    foreach ($label in 'large','small','largeFrames','smallFrames') {
        foreach ($delta in 120,-120) {
            $n = if ($delta -eq 120) { 120 } else { 40 }
            $callbacks = if ($label.EndsWith('Frames')) { '10,20,30' } else { '' }
            $points = foreach ($i in 1..$n) { "$i,$($i*16),$($i*16+2),$($i*16+3)" }
            $series += "trace|img=$label|delta=$delta|freq=1000|edge=120|stop=2500|resize=20,25,800,400|frames=$callbacks|events=$($points -join ';')"
            $ops = foreach ($i in 1..$n) { "$($i*16+1),$($i*16+3),5" }
            $series += "work|img=$label|delta=$delta|freq=1000|ops=$($ops -join ';')"
            $series += "wheel|img=$label|delta=$delta|count=$n|maxMs=2.000|p95Ms=2.000"
        }
    }
    $gate = 'flow:preview-wheel-trace'
    Assert-Probe 'complete timeline of both image sizes' preview-zoom-perf ($series+'done') $gate PASS $traced
    Assert-Probe 'missing operation timeline' preview-zoom-perf (($series -notmatch '^work\|img=large\|')+'done') $gate FAIL $traced
    Assert-Probe 'duplicate operation timeline' preview-zoom-perf ($series+@($series[2],'done')) $gate FAIL $traced
    Assert-Probe 'recording requested but absent' preview-zoom-perf @($mode,'done') $gate FAIL $traced
    Assert-Probe 'mixed-up timeline pair' preview-zoom-perf (($series -replace 'trace\|img=largeFrames','trace|img=large')+'done') $gate FAIL $traced
    Assert-Probe 'one missing timeline tick' preview-zoom-perf (($series -replace ';40,640,642,643','')+'done') $gate FAIL $traced

    # A fast run with missing, clipped or substituted pixels is not evidence.
    $geometry = @($mode)
    foreach ($label in 'large','small','largeFrames','smallFrames') {
        $large = $label.StartsWith('large')
        $display = if ($large) { '3840x2160' } else { '900x300' }
        $fit = if ($large) { '1381x777' } else { $display }
        $ratio = if ($large) { '2.7806' } else { '1.0000' }
        $x,$y = $display.Split('x')
        $geometry += "sharp|img=$label|fitPx=$fit|zoomPx=$display|cardPx=$display"
        $geometry += "windcost|img=$label|displayLong=96.0|expectedLong=96.0|overflow=1.00000|n=3"
        $geometry += "clamps|img=$label|scaleAfterUp=8.000000|scaleAfterDown=0.1|origin=0.000;0.000"
        $geometry += "window|img=$label|fit=626.0x295.3|up=2201.3x820.7|upOverflow=2.207|down=240.0x116.7"
        $geometry += "actual|img=$label|square=True|squareWindow=112.0x112.0|expected=$ratio|scale=$ratio|stillSquare=False|pixelsX=$x|pixelsY=$y"
    }
    $geometry += 'done'
    foreach ($check in 'screen-pixels','dblclick-actual-size','zoom-sharp','zoom-clamps','window-follows-zoom','zoom-settled-small','zoom-settled-large') {
        Assert-Probe "all four views: $check" preview-zoom-perf $geometry "flow:preview-$check" PASS $local
    }
    Assert-Probe 'small observed pixels cannot be clipped' preview-zoom-perf ($geometry -replace 'pixelsX=900','pixelsX=897') 'flow:preview-screen-pixels' FAIL $local
    Assert-Probe 'frame run missing' preview-zoom-perf ($geometry -notmatch '^actual\|img=smallFrames') 'flow:preview-screen-pixels' FAIL $local
    Assert-Probe 'no duplicate geometry' preview-zoom-perf (@($geometry[1]) + $geometry) 'flow:preview-zoom-sharp' FAIL $local
    Assert-Probe 'wrong small source' preview-zoom-perf ($geometry -replace 'zoomPx=900x300','zoomPx=320x106') 'flow:preview-zoom-sharp' FAIL $local
    Assert-Probe 'small square did not restore' preview-zoom-perf ($geometry -replace 'expected=1.0000\|scale=1.0000','expected=1.0000|scale=1.2500') 'flow:preview-dblclick-actual-size' FAIL $local
    Assert-Probe 'frame square wrong width' preview-zoom-perf ($geometry -replace '112.0x112.0','98.0x112.0') 'flow:preview-dblclick-actual-size' FAIL $local
    Assert-Probe 'missed lower bound in frame pass' preview-zoom-perf ($geometry -replace 'img=smallFrames\|displayLong=96.0','img=smallFrames|displayLong=120.0') 'flow:preview-zoom-settled-small' FAIL $local
    Assert-Probe 'small image not clamped' preview-zoom-perf ($geometry -replace 'img=small\|scaleAfterUp=8','img=small|scaleAfterUp=7') 'flow:preview-zoom-clamps' FAIL $local
    Assert-Probe 'missing small window measurement' preview-zoom-perf ($geometry -notmatch '^window\|img=smallFrames') 'flow:preview-window-follows-zoom' FAIL $local
    Assert-Probe 'duplicate pixel field' preview-zoom-perf ($geometry -replace 'pixelsX=3840','pixelsX=123|pixelsX=3840') 'flow:preview-screen-pixels' FAIL $local
    Assert-Probe 'duplicate wheel end' preview-zoom-perf ($geometry+'done') 'flow:preview-timing-complete' FAIL $local
    Assert-Probe 'diagnostic samples are not normal measurements' preview-zoom-perf ($series+'done') 'flow:preview-timing-complete' FAIL $local

    $replay = Join-Path $root 'archived.log'
    $geometry | Set-Content -LiteralPath $replay -Encoding ASCII
    $reader = Join-Path $root 'probe-preview-zoom-perf.ps1'
    $saved = @(& $reader -LocalInput -ReplayLog $replay)
    if (@($saved | Where-Object { $_.Check -eq 'flow:preview-screen-pixels' -and $_.Status -eq 'PASS' }).Count -ne 1) {
        throw 'cannot replay existing geometry'
    }
    Write-Host 'PASS recheck a saved log without starting the app'
    foreach ($extra in @(@{Exe='unused.exe'}, @{MetricsFile=(Join-Path $root 'new.metrics.jsonl')})) {
        $rejected = $false
        try { & $reader -LocalInput -ReplayLog $replay @extra | Out-Null }
        catch { $rejected = $_.Exception.Message -match 'replay is local' }
        if (!$rejected) { throw 'replay accepted a fresh measurement option' }
        Write-Host "PASS replay refuses $($extra.Keys)"
    }

    $full = 'stream|pass=whole|state=Finished|chars=5040|seconds=8.4|pings=270|inputMaxMs=65|inputP95Ms=12|longestOpMs=70|busyPct=15|sameAsFresh=True|pairs=0'
    $paired = $full.Replace('pass=whole','pass=sentence').Replace('pairs=0','pairs=24')
    $stopped = 'stop|waiting=True|generating=True|kept=True|retry=True'
    $gate = 'perf:stream-input-latency'
    Assert-Probe 'complete stream timings' stream-jank @($full,$paired,$stopped,'done') $gate PASS
    Assert-Probe 'no stream pings' stream-jank @($full,$paired.Replace('pings=270','pings=0'),$stopped,'done') $gate FAIL
    Assert-Probe 'too few stream pings' stream-jank @($full,$paired.Replace('pings=270','pings=99'),$stopped,'done') $gate FAIL
    Assert-Probe 'UI budget includes final work' stream-jank @($full,$paired.Replace('longestOpMs=70','longestOpMs=100.1'),$stopped,'done') 'perf:stream-longest-ui-work' FAIL
    Assert-Probe 'UI budget boundary' stream-jank @($full,$paired.Replace('longestOpMs=70','longestOpMs=100'),$stopped,'done') 'perf:stream-longest-ui-work' PASS
    Assert-Probe 'duplicate stream field' stream-jank @($full,$paired.Replace('pings=270','pings=0|pings=270'),$stopped,'done') $gate FAIL
    Assert-Probe 'incomplete pass key' stream-jank @($full,$paired.Replace('pass=sentence|',''),$stopped,'done') $gate FAIL
    Assert-Probe 'duplicate stream end' stream-jank @($full,$paired,$stopped,'done','done') $gate FAIL
    Assert-Probe 'stream p95 missing' stream-jank @($full.Replace('inputP95Ms=12|',''),$paired,$stopped,'done') $gate FAIL
    Assert-Probe 'negative stream latency' stream-jank @($full,$paired.Replace('Ms=12|','Ms=-1|'),$stopped,'done') $gate FAIL
    Assert-Probe 'duplicate stream pass' stream-jank @($full,$full,$paired,$stopped,'done') $gate FAIL
    Assert-Probe 'stream interrupted' stream-jank @($full,$paired,$stopped,'error=failed','done') $gate FAIL
    Assert-Probe 'duplicate stop evidence' stream-jank @($full,$paired,$stopped,$stopped,'done') 'flow:stream-stop' FAIL
    Assert-Probe 'empty paired render' stream-jank @($full,$paired.Replace('chars=5040','chars=0'),$stopped,'done') 'flow:stream-renders-everything' FAIL
    Assert-Probe 'paired content mismatch' stream-jank @($full,$paired.Replace('True','False'),$stopped,'done') 'flow:stream-renders-everything' FAIL

    function Assert-Summon([string]$Name, [string[]]$Fixture, [bool]$ShouldPass) {
        $failure = $null
        try {
            & (Join-Path $root 'measure-hot-summon.ps1') -Exe (Join-Path $root 'lib.ps1') -LocalFocus | Out-Null
        } catch { $failure = $_.Exception.Message }
        if (($null -eq $failure) -ne $ShouldPass) { throw "$Name expected success=$ShouldPass, error=$failure" }
        Write-Host "PASS $Name"
    }
    $warm = @('seed|rows=20000|runs=100|render=Default|tier=2','focus=wpf')
    foreach ($policy in 'lightweight','steady') {
        foreach ($i in 1..100) {
            $warm += "summon|run=$i|ms=90.000|mode=$policy|show=20.000|layout=70.000"
        }
        foreach ($i in 1..4) {
            $warm += 'query|hits=1|ms=12.00'
            $warm += 'input|wait=120.00|apply=15.00|layout=30.00|total=165.00'
        }
        $warm += "$policy|runs=100|p50=90.00|p95=90.00|max=90.00|within=True"
    }
    $warm += 'done'
    Assert-Summon 'complete timing run' $warm $true
    Assert-Summon 'duplicate summon' ($warm -replace 'run=99\|','run=98|') $false
    Assert-Summon 'duplicate mode line' ($warm[0..1] + $warm[1..($warm.Count-1)]) $false
    Assert-Summon 'missing policy summary verdict' ($warm -replace 'within=True','within=False') $false
    Assert-Summon 'reported maximum differs from sample' ($warm -replace 'max=90\.00','max=119.00') $false
    Assert-Summon 'query with malformed duration' ($warm -replace 'hits=1\|ms=12.00','hits=1|ms=..') $false
    Assert-Summon 'input phases do not sum to total' ($warm -replace 'total=165.00','total=2.00') $false
    Assert-Summon 'wrong render mode' ($warm -replace 'render=Default','render=SoftwareOnly') $false
    $slow = $warm -replace 'ms=90\.000','ms=160.000' -replace 'layout=70\.000','layout=140.000'
    Assert-Summon 'misleading timing summary' $slow $false
    Assert-Summon 'missing query replay' ($warm -notmatch '^query\|') $false
    Assert-Summon 'over budget' ($slow -replace '=90\.00\|','=160.00|' -replace 'within=True','within=False') $false
} finally {
    $env:TEMP = $previousTemp
    Remove-Item -LiteralPath $root -Recurse -Force
}
