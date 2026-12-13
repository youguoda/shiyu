# Offline diagnostics. Times share one Stopwatch origin per image pass.
# Overlap means intersection with a synchronous resize, not proof of causality.
function Read-WheelSegment([string]$Line, [string]$Summary, [string]$Work = '') {
    $ErrorActionPreference = 'Stop'
    if ($Line -cnotmatch '^trace\|img=((?:large|small)(?:Frames)?)\|delta=(-?120)\|freq=(\d+)\|edge=(\d+)\|stop=(\d+)\|resize=([^|]*)\|frames=([^|]*)\|events=([^|]+)$') {
        throw 'malformed wheel timeline'
    }
    $label = $Matches[1]
    $delta = [int]$Matches[2]
    $freq = [long]$Matches[3]
    $edge = [long]$Matches[4]
    $stop = [long]$Matches[5]
    $sizes = $Matches[6]
    $frames = $Matches[7]
    $events = $Matches[8].Split(';')
    $count = if ($delta -gt 0) { 120 } else { 40 }
    if ($freq -le 0 -or $edge -le 0 -or $edge -gt $stop -or $events.Count -ne $count) {
        throw 'incomplete wheel timeline or invalid clock'
    }
    if ($Summary -cnotmatch "^wheel\|img=$label\|delta=$delta\|count=$count\|maxMs=(\d+\.\d{3})\|p95Ms=(\d+\.\d{3})$") {
        throw 'missing matching wheel summary'
    }
    $reportedMax = [double]$Matches[1]
    $reportedP95 = [double]$Matches[2]
    # Only outer operations are recorded. Measuring intersections with the
    # individual wait avoids charging a whole render to every queued tick.
    $last = 0L
    $ops = @(if ($Work) {
        if ($Work -cnotmatch "^work\|img=$label\|delta=$delta\|freq=$freq\|ops=([^|]+)$") {
            throw 'mismatched dispatcher series'
        }
        foreach ($op in $Matches[1].Split(';')) {
            if ($op -cnotmatch '^(\d+),(\d+),([1-9]|10)$') { throw 'malformed dispatcher operation' }
            $from = [long]$Matches[1]
            $to = [long]$Matches[2]
            if ($from -lt $last -or $to -lt $from -or $to -gt $stop) { throw 'invalid outer operation interval' }
            $last = $to
            [pscustomobject]@{ from=$from; to=$to; priority=[int]$Matches[3] }
        }
    })
    $last = 0L
    $changes = @(foreach ($size in $sizes.Split(';')) {
        if ($size -cnotmatch '^(\d+),(\d+),([1-9]\d*),([1-9]\d*)$') { throw 'invalid resize' }
        $from = [long]$Matches[1]
        $to = [long]$Matches[2]
        if ($from -lt $last -or $from -gt $to -or $to -gt $edge) { throw 'resize out of order' }
        $last = $to
        [pscustomobject]@{ from=$from; to=$to; width=[int]$Matches[3]; height=[int]$Matches[4] }
    })
    if ($label.EndsWith('Frames') -ne ($frames.Length -gt 0)) { throw 'wrong frame mode' }
    $last = 0L
    $callbacks = @(if ($frames) {
        foreach ($frame in $frames.Split(',')) {
            if ($frame -cnotmatch '^\d+$' -or [long]$frame -lt $last -or [long]$frame -gt $stop) { throw 'invalid frame time' }
            $last = [long]$frame
            $last
        }
    })
    $previousPost = $previousEnd = 0L
    $firstAfter = $after = $overlapping = $other = $withFrame = 0
    $maxOverlap = $maxHandler = 0L
    $maxRender = $maxOutside = 0L
    $tracked = $lateBusy = $lateRender = $cursor = 0
    $late = [Collections.Generic.List[int]]::new()
    $waits = @(for ($i = 0; $i -lt $events.Count; $i++) {
        if ($events[$i] -cnotmatch '^(\d+),(\d+),(\d+),(\d+)$' -or [int]$Matches[1] -ne $i+1) {
            throw 'invalid input number'
        }
        $post = [long]$Matches[2]
        $start = [long]$Matches[3]
        $end = [long]$Matches[4]
        if ($post -lt $previousPost -or $start -lt $post -or $start -lt $previousEnd -or
            $end -lt $start -or $end -gt $stop) { throw 'invalid event times' }
        if (!$i -and $changes[0].from -lt $end) { throw 'resize before first input completed' }
        $previousPost = $post
        $previousEnd = $end
        $maxHandler = [Math]::Max($maxHandler, $end - $start)
        if (!$firstAfter -and $post -ge $edge) { $firstAfter = $i+1 }
        $overlap = 0L
        foreach ($change in $changes) {
            $overlap += [Math]::Max(0L, [Math]::Min($change.to,$start) - [Math]::Max($change.from,$post))
        }
        $maxOverlap = [Math]::Max($maxOverlap,$overlap)
        $wait = ($start - $post) * 1000.0 / $freq
        if ($Work) {
            while ($cursor -lt $ops.Count -and $ops[$cursor].to -lt $post) { $cursor++ }
            $occupied = $rendered = 0L
            $handler = $false
            for ($j=$cursor; $j -lt $ops.Count -and $ops[$j].from -le $start; $j++) {
                $op = $ops[$j]
                $span = [Math]::Min($start,$op.to) - [Math]::Max($post,$op.from)
                $occupied += $span
                if ($op.priority -eq 7) { $rendered += $span }
                if ($op.priority -eq 5 -and $op.from -le $start -and $op.to -ge $end) { $handler = $true }
            }
            if (!$handler) { throw 'wheel handler missing its Input operation' }
            $tracked++
            $maxRender = [Math]::Max($maxRender,$rendered)
            $maxOutside = [Math]::Max($maxOutside,$start - $post - $occupied)
            if ($wait -gt 50 -and 2 * $occupied -ge $start - $post) { $lateBusy++ }
            if ($wait -gt 50 -and 2 * $rendered -ge $start - $post) { $lateRender++ }
        }
        if ($wait -gt 50) {
            $late.Add($i+1)
            if ($post -ge $edge) { $after++ }
            elseif ($overlap) { $overlapping++ }
            else { $other++ }
            foreach ($frame in $callbacks) {
                if ($post -le $frame -and $frame -lt $start) { $withFrame++; break }
            }
        }
        $wait
    })
    # Match the existing probe's conservative zero-based percentile exactly.
    $sorted = @($waits | Sort-Object)
    $p95 = $sorted[[int][Math]::Floor($count*.95)]
    if ([Math]::Abs($sorted[-1] - $reportedMax) -gt .000501 -or [Math]::Abs($p95 - $reportedP95) -gt .000501) {
        throw 'wheel statistics disagree with individual events'
    }
    [pscustomobject]@{
        image=$label; delta=$delta; ticks=$count; firstAfterEdge=$firstAfter; late=$late.Count; lateTicks=($late -join ',')
        duringResize=$overlapping; afterEdge=$after; other=$other; lateWithFrame=$withFrame
        maxOverlapMs=[Math]::Round($maxOverlap * 1000.0 / $freq,3)
        maxHandlerMs=[Math]::Round($maxHandler * 1000.0 / $freq,3)
        tracked=$tracked
        lateBusy=$(if ($Work) { $lateBusy })
        lateRender=$(if ($Work) { $lateRender })
        maxRenderMs=$(if ($Work) { [Math]::Round($maxRender * 1000.0 / $freq,3) })
        maxOutsideMs=$(if ($Work) { [Math]::Round($maxOutside * 1000.0 / $freq,3) })
        resizeCount=$changes.Count; frames=$callbacks.Count; p95Ms=$reportedP95; maxMs=$reportedMax
    }
}

function Read-WheelTimeline([string[]]$Lines, [switch]$RequireWork) {
    $traces = @($Lines -cmatch '^trace\|')
    $ops = @($Lines -cmatch '^work\|')
    if (($RequireWork -or $ops.Count) -and $ops.Count -ne 8) { throw 'incomplete dispatcher series' }
    if ($traces.Count -ne 8 -or $Lines[-1] -cne 'done' -or ($Lines -cmatch '^error\|') -or
        @($Lines -cmatch '^wheel\|').Count -ne 8) { throw 'incomplete wheel trace' }
    $result = @(foreach ($label in 'large','small','largeFrames','smallFrames') {
        foreach ($delta in 120,-120) {
            $pair = "img=$label\|delta=$delta\|"
            $trace = @($traces -cmatch "^trace\|$pair")
            $summary = @($Lines -cmatch "^wheel\|$pair")
            if ($trace.Count -ne 1 -or $summary.Count -ne 1) { throw 'duplicate or missing series' }
            $work = @($ops -cmatch "^work\|$pair")
            if ($ops.Count -and $work.Count -ne 1) { throw 'duplicate or missing dispatcher series' }
            Read-WheelSegment $trace[0] $summary[0] ($work -join '')
        }
    })
    return $result
}
