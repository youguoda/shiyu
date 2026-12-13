# Shared offline reader. Never infer missing observations, force collection or
# modify an earlier sample. Throw on incomplete evidence; FAIL on a real limit.
function Read-ResourceRun {
    param(
        [Parameter(Mandatory)][string]$Directory,
        [Parameter(Mandatory)][ValidateSet('idle','mixed','copies','external')][string]$Load,
        [Parameter(Mandatory)][ValidateRange(1,1440)][int]$Minutes,
        [ValidateSet('default','software')][string]$Render = 'default',
        [switch]$Legacy
    )
    $ErrorActionPreference = 'Stop'
    $external = $Load -eq 'external'
    if ($Legacy -and $Load -ne 'idle') { throw 'legacy reader only supports old idle logs' }
    $name = if ($external) { 'memory.jsonl' } else { 'soak.log' }
    $lines = [IO.File]::ReadAllLines((Join-Path $Directory $name))
    $last = $Minutes * 2
    $offset = 0
    if (!$external) {
        if (!$Legacy) {
            if ($lines[0] -cne "soak|load=$Load|render=$Render|minutes=$Minutes") { throw 'missing or incorrect run header' }
            $offset = 1
        }
        if ($lines[-1] -cne 'done' -or $lines -match '^error') { throw 'error or missing completion marker' }
    }
    if ($lines.Count -ne $last + 1 + $offset + [int](!$external)) { throw 'incorrect sample count' }
    $options = @{}
    if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) { $options.DateKind = 'String' }
    $samplePattern = '^sample\|index=(\d+)\|ms=(\d+)\|ws=(\d+)\|priv=(\d+)\|gc=(\d+)\|cpuMs=(\d+)\|handles=(\d+)\|threads=(\d+)\|gdi=(\d+)\|user=(\d+)\|entries=(\d+)\|text=(\d+)\|image=(\d+)\|files=(\d+)$'
    if ($Load -eq 'mixed') {
        $samplePattern = $samplePattern.TrimEnd('$') + '\|previews=(\d+)\|translations=(\d+)$'
    }
    $oldPattern = '^sample\|tag=(start|c\d+|end)\|t=(\d+\.\d{3})\|ws=(\d+)\|priv=(\d+)\|gc=(\d+)\|cpuMs=(\d+)\|handles=(\d+)\|entries=(\d+)$'
    $previous = $null
    $maxGap = 0
    $minGap = [long]::MaxValue
    $samples = @(for ($i = 0; $i -le $last; $i++) {
        $line = $lines[$i+$offset]
        $threads = $gdi = $user = $gc = $entries = $previews = $translations = $null
        if ($external) {
            $item = $line | ConvertFrom-Json @options
            foreach ($field in 'index','elapsedMs','workingBytes','privateBytes','handles','threads','cpuMs') {
                $value = $item.$field
                if (($value -isnot [int] -and $value -isnot [long]) -or $value -lt 0) { throw "invalid $field at $i" }
            }
            if ($item.index -ne $i) { throw "wrong index at $i" }
            if ($item.render -isnot [string] -or $item.render -cne $Render) { throw "wrong renderer at $i" }
            $ms = $item.elapsedMs
            $ws = $item.workingBytes
            $priv = $item.privateBytes
            $cpu = $item.cpuMs
            $handles = $item.handles
            $threads = $item.threads
            $utc = [datetime]::ParseExact($item.utc,'o',[cultureinfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind)
            if (!$i) { $origin = $utc }
            if ($utc.Kind -ne 'Utc' -or [Math]::Abs(($utc - $origin).TotalMilliseconds - $ms) -gt 15000) {
                throw "wall clock discontinuity at $i"
            }
        } elseif ($Legacy) {
            if ($line -cnotmatch $oldPattern) { throw "invalid legacy sample at $i" }
            $tag = if (!$i) { 'start' } elseif ($i -eq $last) { 'end' } else { "c$i" }
            if ($Matches[1] -cne $tag) { throw "wrong index at $i" }
            $ms = [long]([double]$Matches[2] * 60000)
            $ws = [long]$Matches[3] * 1MB
            $priv = [long]$Matches[4] * 1MB
            $gc = [long]$Matches[5] * 1MB
            $cpu = [long]$Matches[6]
            $handles = [int]$Matches[7]
            $entries = [int]$Matches[8]
        } else {
            if ($line -cnotmatch $samplePattern) { throw "malformed sample at $i" }
            if ([int]$Matches[1] -ne $i) { throw "wrong index at $i" }
            $ms = [long]$Matches[2]
            $ws = [long]$Matches[3]
            $priv = [long]$Matches[4]
            $gc = [long]$Matches[5]
            $cpu = [long]$Matches[6]
            $handles = [int]$Matches[7]
            $threads = [int]$Matches[8]
            $gdi = [int]$Matches[9]
            $user = [int]$Matches[10]
            $entries = [int]$Matches[11]
            if (!$gdi -or !$user) { throw "missing GUI counters at $i" }
            $expected = if ($Load -eq 'copies') { $i } else { 0 }
            foreach ($field in 12..14) {
                if ([int]$Matches[$field] -ne $expected) { throw "missing copy load at $i" }
            }
            if ($Load -eq 'mixed') {
                $previews = [int]$Matches[15]
                $translations = [int]$Matches[16]
                if ($previews -ne [Math]::Floor(($entries-17)/5) -or $translations -ne [Math]::Floor(($entries-17)/25) -or
                    ($i -eq $last -and (!$previews -or !$translations))) { throw "missing mixed activity at $i" }
            }
        }
        if (!$i -and $ms -ge 1000) { throw 'late start sample' }
        if ($i -eq $last -and $ms -lt $Minutes*60000) { throw 'duration too short' }
        if ([Math]::Abs($ms - $i*30000) -ge 15000) { throw "missed time slot at $i" }
        if (!$handles -or !$ws -or !$priv) { throw "invalid process readings at $i" }
        if ($null -ne $threads -and !$threads) { throw "zero threads at $i" }
        if (!$external) {
            if (!$i -and $entries -ne 17) { throw 'incorrect seed count' }
            if (($Load -eq 'copies' -and $entries -ne 17 + 3*$i) -or
                ($Load -eq 'idle' -and $entries -ne 17) -or
                ($Load -eq 'mixed' -and $i -gt 0 -and $entries -le $previous.entries)) { throw "inconsistent load at $i" }
        }
        if ($i) {
            $gap = $ms - $previous.elapsedMs
            if ($gap -lt 15000 -or $gap -gt 45000) { throw "sample gap at $i" }
            if ($cpu -lt $previous.cpuMs) { throw "decreasing CPU at $i" }
            if ($gap -lt $minGap) { $minGap = $gap }
            if ($gap -gt $maxGap) { $maxGap = $gap }
        }
        $previous = [pscustomobject]@{
            index=$i; elapsedMs=$ms; minutes=$ms/60000.0; wsMiB=$ws/1MB; privateMiB=$priv/1MB
            managedMiB=$(if ($null -ne $gc) { $gc/1MB }); cpuMs=$cpu; handles=$handles
            threads=$threads; gdi=$gdi; user=$user; entries=$entries; previews=$previews; translations=$translations
        }
        $previous
    })

    # Each new run has its own directory. Include both days and rotated files.
    $logs = @(Get-ChildItem -LiteralPath (Join-Path $Directory 'logs') -File -Filter 'shiyu-*.log*' |
        Where-Object Name -Match '^shiyu-\d{8}\.log(\.1)?$' |
        Sort-Object @{Expression={$_.Name.Substring(0,14)}},@{Expression={$_.Name};Descending=$true})
    $events = 0
    $recorded = @(0,0,0)
    $position = 0
    $maxDeviation = 0
    foreach ($file in $logs) {
        # FileLogSink rotates at 1 MiB. Close the file before validation:
        # Windows PowerShell 5 can retain an interrupted ReadLines enumerator.
        foreach ($line in [IO.File]::ReadAllLines($file.FullName)) {
            if ($line -cmatch '^\S+ error ') { throw 'application error event during soak' }
            if ($line -cnotmatch '^\S+ info \w+') { throw 'invalid application log' }
            $events++
            if ($line -cnotmatch '^\S+ info ClipboardRecorded(?: |$)') { continue }
            if ($line -cnotmatch '^(\S+) info ClipboardRecorded kind=([012])(?: |$)') { throw 'invalid recorded event' }
            $stamp = [DateTimeOffset]::ParseExact($Matches[1],'yyyy-MM-ddTHH:mm:ss.fffzzz',[cultureinfo]::InvariantCulture)
            $kind = [int]$Matches[2]
            if ($kind -ne $position % 3) { throw "wrong order at copy $position" }
            if (!$position) { $start = $stamp }
            $deviation = [Math]::Abs(($stamp - $start).TotalMilliseconds - $position*10000)
            if ($deviation -gt 2000) { throw "wrong cadence at copy $position" }
            if ($deviation -gt $maxDeviation) { $maxDeviation = $deviation }
            $recorded[$kind]++
            $position++
        }
    }
    if (!$events) { throw 'no application log evidence' }
    $expected = if ($Load -eq 'copies') { $last } else { 0 }
    if (@($recorded | Where-Object { $_ -ne $expected }).Count) { throw 'wrong number of recorded events by kind' }
    $first = $samples[0]
    $end = $samples[-1]
    $drift = $end.wsMiB - $first.wsMiB
    $hourly = @(for ($i=120; $i -le $last; $i+=120) {
        $window = $samples[($i-120)..$i]
        $wsStats = $window | Measure-Object wsMiB -Minimum -Maximum
        $handleStats = $window | Measure-Object handles -Minimum -Maximum
        [pscustomobject]@{
            hour=$i/120; wsMin=$wsStats.Minimum; wsMax=$wsStats.Maximum; wsEnd=$samples[$i].wsMiB
            privateEnd=$samples[$i].privateMiB; handlesMin=$handleStats.Minimum; handlesMax=$handleStats.Maximum
            handlesEnd=$samples[$i].handles; gdiEnd=$samples[$i].gdi; userEnd=$samples[$i].user
            cpuMs=$samples[$i].cpuMs - $samples[$i-120].cpuMs
        }
    })
    $idle = $Load -in 'idle','external'
    $status = 'SMOKE'
    if ($idle -and $Minutes -ge 60) { $status = if ($samples[120].wsMiB -le 120) { 'PASS' } else { 'FAIL' } }
    if ($Load -eq 'copies' -and $Minutes -eq 1440) {
        $status = if (5*$end.wsMiB -le 6*$first.wsMiB) { 'PASS' } else { 'FAIL' }
    }
    if ($drift -gt 60 -and $Load -ne 'external') { $status = 'FAIL' }
    [pscustomobject]@{
        complete=$true; load=$Load; render=$Render; legacy=[bool]$Legacy; requestedMinutes=$Minutes
        status=$status; minGapMs=$minGap; maxGapMs=$maxGap; cpuDeltaMs=$end.cpuMs-$first.cpuMs
        driftMiB=$drift; growthPercent=100*$drift/$first.wsMiB; events=$events; errors=0
        recorded=$position; maxCopyDeviationMs=$maxDeviation; hourly=$hourly; samples=$samples
    }
}
