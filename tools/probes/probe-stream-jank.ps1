# probe-stream-jank.ps1 - the translation panel stays responsive while a language
# model streams a long answer (user report 2026-10-15: while the LLM was writing,
# the output came in jerks, dragging the scrollbar stuttered, and Windows sometimes
# showed the panel as not responding).
#
# The DEBUG command "stream-jank" opens the panel on a long source text with
# SHIYU_FAKE_BACKEND=stream: a fake backend that streams a ~6000-character
# Markdown answer (headings, paragraphs, lists, quotes, code, tables) in 3-9
# character pieces, 100 pieces a second, the way a real model does. While it
# streams, a no-op is posted at Input priority every 25 ms - mouse and keyboard
# input wait at that level - and its wait is measured; dispatcher hooks record
# the longest single piece of UI-thread work. Afterwards a fresh box renders the
# whole answer at once, and its text must equal what the panel built piece by piece.
# Then the panel switches to sentence-by-sentence view and streams the answer again,
# measured the same way (the pairs list refreshes as the text grows).
#
# Before the fix (2026-10-15): input waited up to 15.2 s, one stretch of UI work
# lasted 15.2 s (Windows calls a window hung after 5 s), the UI was busy 98% of the
# time, and the stream itself slowed from 8.4 s to 16.1 s.
#
# Checks (both passes):
#   - perf:stream-input-latency      input waited at most 150 ms, 95% of the time at most 50 ms
#   - perf:stream-longest-ui-work    no single piece of UI-thread work took more than 100 ms
#   - flow:stream-renders-everything both streams finished; the whole-text panel shows exactly
#                                    what a fresh render of the full answer shows, and the
#                                    sentence view has pairs
#
# ASCII only (see lib.ps1 header).

param([string]$Exe = '', [switch]$Software, [string]$MetricsFile = '', [string]$EnvironmentTag = 'local')

. (Join-Path $PSScriptRoot 'lib.ps1')

if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$session = $null
if ($MetricsFile) {
    . (Join-Path $PSScriptRoot '..\benchmarks\metrics.ps1')
    $session = New-PerfSession $Exe $(if ($Software) { 'software' } else { 'default' }) $EnvironmentTag
}

$CheckNames = @('perf:stream-input-latency', 'perf:stream-longest-ui-work', 'flow:stream-renders-everything', 'flow:stream-stop')

# A long clipboard, the way "translate the clipboard" gets one.
$source = (1..12 | ForEach-Object {
    "Paragraph $_ of the probe source. It is long enough to wrap several times in the panel, " +
    "because people translate whole articles off the clipboard, not just one line."
}) -join ' '

$dataDir = Join-Path $env:TEMP 'shiyu-probe-run\stream-jank'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dataDir 'stream-jank.log'
Remove-Item $log -ErrorAction SilentlyContinue

$p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd 'stream-jank' -Text $source -ExtraEnv @{
    SHIYU_FAKE_BACKEND = 'stream'
    SHIYU_PROBE_CLIPBOARD = '0'
    SHIYU_SOFTWARE_RENDER = $(if ($Software) { '1' } else { '0' })
}
try {
    $deadline = (Get-Date).AddSeconds(120)
    $done = $false
    while ((Get-Date) -lt $deadline -and -not $done -and -not $p.HasExited) {
        Start-Sleep -Milliseconds 500
        if (Test-Path $log) {
            $done = @(Get-Content $log -Encoding UTF8 | Where-Object { $_ -eq 'done' }).Count -gt 0
        }
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}

$passes = @{}
$raw = @()
$malformed = $false
if (Test-Path $log) {
    $raw = @(Get-Content $log -Encoding UTF8)
    foreach ($line in $raw) {
        if ($line -match '^stream\|(.*)$') {
            $fields = @{}
            foreach ($pair in $Matches[1].Split('|')) {
                $kv = $pair.Split('=', 2)
                if ($kv.Count -ne 2 -or !$kv[0] -or $fields.ContainsKey($kv[0])) { $malformed = $true; break }
                $fields[$kv[0]] = $kv[1]
            }
            if ($fields['pass'] -cnotin 'whole','sentence') { $malformed = $true; break }
            $passes[$fields['pass']] = $fields
        }
    }
}

if ($malformed -or $raw.Count -ne 4 -or $raw[-1] -cne 'done' -or ($raw -match '^error') -or @($raw -match '^stream\|').Count -ne 2 -or
    -not $passes.ContainsKey('whole') -or -not $passes.ContainsKey('sentence')) {
    foreach ($name in $CheckNames) { Add-Check $name 'FAIL' 'incomplete, duplicate or interrupted stream run' }
    if ($session) {
        Write-PerfRows $MetricsFile @(foreach ($pass in 'whole','sentence') {
            New-PerfPair $session 'stream.input' $pass 0 $null $null $false
            New-PerfMissing $session 'stream.ui.max' $pass 'INCOMPLETE'
        })
    }
    return $script:Checks
}

function Get-PassDetail($f) {
    return '{0}: input waited max {1} ms, p95 {2} ms over {3} pings; longest UI work {4} ms; UI busy {5}% of {6}s, {7} chars' -f `
        $f['pass'], $f['inputMaxMs'], $f['inputP95Ms'], $f['pings'], $f['longestOpMs'], $f['busyPct'], $f['seconds'], $f['chars']
}

$latencyOk = $true
$longestOk = $true
foreach ($f in @($passes['whole'], $passes['sentence'])) {
    if ($f['pings'] -notmatch '^[1-9]\d{2,5}$' -or $f['inputMaxMs'] -notmatch '^\d+(\.\d+)?$' -or
        $f['inputP95Ms'] -notmatch '^\d+(\.\d+)?$' -or [double]$f['inputMaxMs'] -gt 150 -or
        [double]$f['inputP95Ms'] -gt 50 -or [double]$f['inputP95Ms'] -gt [double]$f['inputMaxMs']) { $latencyOk = $false }
    if ($f['longestOpMs'] -notmatch '^\d+(\.\d+)?$' -or [double]$f['longestOpMs'] -le 0 -or [double]$f['longestOpMs'] -gt 100) { $longestOk = $false }
}
$detail = (Get-PassDetail $passes['whole']) + ' | ' + (Get-PassDetail $passes['sentence'])

if ($latencyOk) {
    Add-Check 'perf:stream-input-latency' 'PASS' $detail
} else {
    Add-Check 'perf:stream-input-latency' 'FAIL' $detail
}

$longestDetail = 'longest UI-thread operation: whole {0} ms, sentence-by-sentence {1} ms' -f `
    $passes['whole']['longestOpMs'], $passes['sentence']['longestOpMs']
if ($longestOk) {
    Add-Check 'perf:stream-longest-ui-work' 'PASS' $longestDetail
} else {
    Add-Check 'perf:stream-longest-ui-work' 'FAIL' $longestDetail
}

$whole = $passes['whole']
$sentence = $passes['sentence']
$renderDetail = 'whole: state {0}, {1} chars, same as a fresh render: {2}; sentence-by-sentence: state {3}, {4} pairs' -f `
    $whole['state'], $whole['chars'], $whole['sameAsFresh'], $sentence['state'], $sentence['pairs']
if ($whole['state'] -eq 'Finished' -and $whole['chars'] -match '^[1-9]\d*$' -and $whole['sameAsFresh'] -eq 'True' `
    -and $sentence['state'] -eq 'Finished' -and $sentence['pairs'] -match '^[1-9]\d*$' `
    -and $sentence['chars'] -eq $whole['chars'] -and $sentence['sameAsFresh'] -eq 'True') {
    Add-Check 'flow:stream-renders-everything' 'PASS' $renderDetail
} else {
    Add-Check 'flow:stream-renders-everything' 'FAIL' $renderDetail
}

$stop = @($raw -match '^stop\|')
$ok = $stop.Count -eq 1 -and $stop[0] -eq 'stop|waiting=True|generating=True|kept=True|retry=True'
Add-Check 'flow:stream-stop' $(if ($ok) { 'PASS' } else { 'FAIL' }) "wait, generate, stop, keep partial text and offer retry: $stop"

if ($session) {
    $complete = @($script:Checks | Where-Object { $_.Check -like 'flow:*' -and $_.Status -ne 'PASS' }).Count -eq 0
    Write-PerfRows $MetricsFile @(foreach ($pass in 'whole','sentence') {
        $f = $passes[$pass]
        $enough = $complete -and $f['pings'] -match '^[1-9]\d{2,5}$'
        New-PerfPair $session 'stream.input' $pass $f['pings'] $f['inputP95Ms'] $f['inputMaxMs'] $enough
        if ($enough -and $f['longestOpMs'] -match '^\d+(\.\d+)?$' -and [double]$f['longestOpMs'] -gt 0) {
            New-PerfMetric $session 'stream.ui.max' $pass ([double]$f['longestOpMs']) 1
        } else { New-PerfMissing $session 'stream.ui.max' $pass 'INCOMPLETE' }
    })
}
return $script:Checks
