# Shared readers. Only complete, ordered child logs may produce a percentile.
function Read-Latency([string[]]$Lines, [string]$Command, [int]$ProcessId, [string]$Render, [int]$Runs) {
    $engine = if ($Render -eq 'software') { 'SoftwareOnly' } else { 'Default' }
    if ($Lines.Count -lt 3 -or $Lines[-1] -cne 'done' -or
        $Lines[0] -cnotmatch "^start\|pid=$ProcessId\|tray=(\d+\.\d{3})\|rows=17\|render=$engine\|tier=([0-2])$") {
        throw 'missing or mismatched process, seed, renderer or end marker'
    }
    $tray = [double]$Matches[1]
    $tier = [int]$Matches[2]
    if ($tray -le 0) { throw 'invalid tray time' }
    if ($Command -eq 'cold-start') {
        if ($Lines.Count -ne 4) { throw 'expected exactly two cold phases' }
        $result = @{ tray=$tray; tier=$tier }
        $index = 0
        foreach ($phase in 'first','released') {
            $index++
            if ($Lines[$index] -cnotmatch "^bar\|phase=$phase\|fromTray=(\d+\.\d{3})\|show=(\d+\.\d{3})\|layout=(\d+\.\d{3})\|total=(\d+\.\d{3})$") {
                throw "invalid cold phase: $phase"
            }
            $elapsed = [double]$Matches[1]
            $show = [double]$Matches[2]
            $layout = [double]$Matches[3]
            $total = [double]$Matches[4]
            if ($elapsed -lt $total -or $show -le 0 -or $layout -lt 0 -or [Math]::Abs($show + $layout - $total) -gt .002) {
                throw "inconsistent cold phase: $phase"
            }
            $result[$phase] = $total
            if ($phase -eq 'first') {
                $result.cold = [Math]::Round($tray + $elapsed,3)
                $result.firstLayout = $layout
            }
            elseif ($tray + $elapsed - $total - $result.cold -lt 380) { throw 'missing lightweight release interval' }
        }
        return [pscustomobject]$result
    }
    if ($Command -ne 'capture-panel' -or $Lines.Count -ne $Runs + 3) { throw 'missing capture samples' }
    $times = @(for ($i = 0; $i -le $Runs; $i++) {
        if ($Lines[$i+1] -cnotmatch "^panel\|run=$i\|capture=(\d+\.\d{3})\|show=(\d+\.\d{3})\|total=(\d+\.\d{3})\|restored=True$") {
            throw "incorrect order, restoration or missing panel sample: $i"
        }
        $capture = [double]$Matches[1]
        $show = [double]$Matches[2]
        $total = [double]$Matches[3]
        if ($capture -le 0 -or $show -le 0 -or [Math]::Abs($capture + $show - $total) -gt .002) {
            throw "inconsistent capture sample: $i"
        }
        if (!$i) { $warmup = $total } else { $total }
    })
    [pscustomobject]@{ times=$times; warmup=$warmup; tier=$tier }
}

# Cross-check the diagnostic intervals against the independently recorded
# endpoints. The library worker overlaps theme preparation, not the bar.
function Read-ColdPhases([string[]]$Lines, $Point) {
    $fields = [ordered]@{
        first = 'window xaml construct session facets page reload placement handle place show activate focus select hint ready'
        launch = 'instance settings messages prepare theme storeJoin shell pipeline tray modules services dispatch'
        library = 'duration overlap'
        'first-window' = 'source attached activated inputStart inputEnd loaded measure arrange renderWork loadedWork inputWork'
    }
    $phases = [ordered]@{}
    $totals = @{}
    foreach ($name in $fields.Keys) {
        $line = @($Lines -cmatch "^$name\|")
        if ($line.Count -ne 1) { throw "expected one $name timing" }
        $parts = $line[0].Split('|')
        $keys = $fields[$name].Split(' ')
        if ($parts.Count -ne $keys.Count + 1) { throw "missing or extra $name interval" }
        $sum = 0.0
        for ($i = 0; $i -lt $keys.Count; $i++) {
            $key = $keys[$i]
            if ($parts[$i+1] -cnotmatch "^$key=(\d{1,8}\.\d{3})$") { throw "invalid interval: $key" }
            $value = [double]$Matches[1]
            $phases[$key] = $value
            $sum += $value
        }
        $totals[$name] = $sum
    }
    $afterTray = $phases.modules + $phases.services + $phases.dispatch
    if ([Math]::Abs($totals.first - $Point.first) -gt .008 -or
        [Math]::Abs($phases.ready - $Point.firstLayout) -gt .001 -or
        [Math]::Abs($Point.cold - $Point.tray - $Point.first - $afterTray) -gt .004 -or
        $totals.launch - $afterTray -gt $Point.tray + .006) { throw 'inconsistent startup or first summon' }
    if ($phases.duration -le 0 -or $phases.overlap -gt $phases.duration -or
        $phases.overlap -gt $phases.theme -or
        $phases.duration - $phases.overlap -gt $phases.prepare + $phases.storeJoin + .003) {
        throw 'inconsistent library worker interval'
    }
    $phases.library = $phases.duration
    $phases.Remove('duration')
    # First six window fields are offsets from the same summon, NOT additional
    # intervals. The focus route can start inside Show, Activate or Focus.
    $begin = $phases.window + $phases.xaml + $phases.construct + $phases.session + $phases.facets + $phases.page + $phases.reload + $phases.placement
    $end = $begin + $phases.handle
    if ($phases.source -lt $begin - .005 -or $phases.attached -lt $phases.source -or
        $phases.attached -gt $end + .005) { throw 'invalid source initialization' }
    foreach ($key in 'activated','inputStart','inputEnd','loaded') {
        if ($phases[$key] -lt $begin - .005 -or $phases[$key] -gt $Point.first) { throw "invalid window event: $key" }
    }
    if ($phases.inputEnd -lt $phases.inputStart -or $phases.measure -le 0 -or $phases.arrange -le 0 -or
        $phases.measure + $phases.arrange -gt $Point.first + .002 -or
        $phases.renderWork + $phases.loadedWork + $phases.inputWork -gt $Point.firstLayout + .002) {
        throw 'inconsistent layout, focus or dispatcher work'
    }
    $phases.beforeSource = [Math]::Round($phases.source - $begin,3)
    $phases.attach = [Math]::Round($phases.attached - $phases.source,3)
    $phases.inputRoute = [Math]::Round($phases.inputEnd - $phases.inputStart,3)
    return [pscustomobject]$phases
}

function Invoke-LatencyProbe([string]$Exe, [string]$Command, [int]$Runs, [string]$Render, [string]$Directory) {
    $log = Join-Path $Directory "$Command.log"
    if (Test-Path -LiteralPath $log) { throw 'expected a new log directory' }
    $child = Start-ProbeApp -Exe $Exe -DataDir $Directory -Cmd $Command -Item "$Runs" -ExtraEnv @{
        SHIYU_SOFTWARE_RENDER = $(if ($Render -eq 'software') { '1' } else { '0' })
        SHIYU_PROBE_CLIPBOARD = '0'
        SHIYU_FAKE_BACKEND = '1'
    }
    try {
        if (!$child.WaitForExit(45000) -or $child.ExitCode -ne 0 -or !(Test-Path -LiteralPath $log)) {
            throw "timeout, aborted or missing $Command log: $log"
        }
        $lines = @(Get-Content -LiteralPath $log -Encoding UTF8)
        if ($lines -match '^error\|') { throw "$Command failed: $($lines -match '^error\|') (see $log)" }
        Read-Latency $lines $Command $child.Id $Render $Runs
    } finally { Stop-ProbeApp $child }
}
