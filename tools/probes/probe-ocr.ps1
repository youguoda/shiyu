# probe-ocr.ps1 - screenshots are read offline (review 2026-10-16 F-07): Windows.Media.Ocr
# recognises the text in an image without network, and recognising in the background does
# not stall the UI thread.
#
# The DEBUG command "ocr" renders a PNG that says a known phrase, recognises it once
# (the text must come back), then recognises six copies while pinging the dispatcher at
# input priority every 25 ms - the waits must stay small.
#
# Checks:
#   - flow:ocr-reads-the-image    the rendered phrase is recognised offline (zh + latin)
#   - flow:ocr-keeps-ui-responsive    the longest input-priority wait during recognition
#                                 stays under 150 ms; a zero-sample run (pings=0) fails
#                                 closed because it proves nothing about responsiveness
#
# ASCII only (see lib.ps1 header).

param([string]$Exe = '')

. (Join-Path $PSScriptRoot 'lib.ps1')

if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks

$dataDir = Join-Path $env:TEMP 'shiyu-probe-run\ocr'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dataDir 'ocr.log'
Remove-Item $log -ErrorAction SilentlyContinue

$p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd 'ocr'
try {
    $deadline = (Get-Date).AddSeconds(90)
    while (-not (Test-Path $log) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
} finally {
    if ($p) { Stop-ProbeApp $p }
}

if (-not (Test-Path $log)) {
    Add-Check 'flow:ocr-reads-the-image' 'FAIL' 'the command wrote no log within 90s'
    Add-Check 'flow:ocr-keeps-ui-responsive' 'FAIL' 'no log: no input-priority samples were recorded'
    return $script:Checks
}

$lines = Read-ProbeLog $log
$raw = @(Get-Content $log -Encoding UTF8)
$complete = $raw.Count -gt 0 -and $raw[-1] -ceq 'done'

if ($lines['error']) {
    Add-Check 'flow:ocr-reads-the-image' 'FAIL' ("the command threw {0}" -f $lines['error']['type'])
    Add-Check 'flow:ocr-keeps-ui-responsive' 'FAIL' 'no latency samples: the command threw before measuring'
    return $script:Checks
}

function ConvertTo-InvariantDouble([string]$Text) {
    $value = 0.0
    if ([double]::TryParse($Text, [System.Globalization.NumberStyles]::Float,
        [System.Globalization.CultureInfo]::InvariantCulture, [ref]$value)) { return $value }
    return -1.0
}

$real = $lines['real']
$ok = $complete -and $real -and $real['available'] -eq 'True' -and $real['ok'] -eq 'True'
$detail = if ($real) { "recogniser available {0}, phrase read back {1}, first pass {2} ms, log complete {3}" -f $real['available'], $real['ok'], $real['ms'], $complete } else { 'no real line' }
Add-Check 'flow:ocr-reads-the-image' $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

$latency = $lines['latency']
$pings = -1
if ($latency -and [int]::TryParse([string]$latency['pings'], [ref]$pings) -eq $false) { $pings = -1 }
$max = if ($latency) { ConvertTo-InvariantDouble ([string]$latency['max']) } else { -1.0 }
$samples = $pings -gt 0
$pingsText = if ($latency -and $null -ne $latency['pings']) { [string]$latency['pings'] } else { 'missing' }
$maxText = if ($latency -and $null -ne $latency['max']) { [string]$latency['max'] } else { 'missing' }
$ok = $complete -and $latency -and $samples -and ($max -ge 0) -and ($max -lt 150)
if (-not $latency) {
    $detail = 'no latency line: no input-priority samples were recorded'
} elseif (-not $samples) {
    $detail = "no input-priority samples: pings=$pingsText, max=$maxText ms; at least one ping is required (zero-sample run cannot pass)"
} elseif ($max -lt 0) {
    $detail = "invalid latency measurement: pings=$pings, max=$maxText ms"
} elseif (-not $complete) {
    $detail = "log incomplete (final done missing): pings=$pings, max=$max ms cannot be trusted"
} elseif ($max -ge 150) {
    $detail = "$pings input-priority pings over a 1.2 s recognition run; longest wait $max ms exceeds bound 150"
} else {
    $detail = "$pings input-priority pings over a 1.2 s recognition run; longest wait $max ms (bound 150)"
}
Add-Check 'flow:ocr-keeps-ui-responsive' $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

return $script:Checks
