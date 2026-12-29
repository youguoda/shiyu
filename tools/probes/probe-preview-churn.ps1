# probe-preview-churn.ps1 - show/takedown churn stress on the preview panel
# (30 cycles over a text, an image and a files card) with memory and handle
# accounting around the whole run.
#
# The DEBUG command "preview-churn" resolves three cards, forces a full GC,
# cycles show -> settle -> takedown -> fade-wait 30 times, forces a GC again
# and reports working set / private-bytes-via-GC / handle deltas plus the
# panel's original-decode cache size.
#
# Checks:
#   flow:churn-completes      the log ends in a single done, has no error| line, and the
#                             churn summary reports cycles=30, cards=True, visible=True,
#                             failedCycle<0; any visible=False/cards=False cycle line or
#                             cycle-count mismatch fails closed
#   flow:churn-originals-cap  the decode cache holds its 4-entry cap
#   perf:churn-workingset     working set grew <= 120 MB (green expected)
#   perf:churn-handles        handle count grew <= 500 (green expected)
#
# ASCII only (see lib.ps1 header).

param([string]$Exe = '')

. (Join-Path $PSScriptRoot 'lib.ps1')

if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks

$dataDir = Join-Path $env:TEMP 'shiyu-probe-run\preview-churn'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dataDir 'preview-churn.log'
Remove-Item $log -ErrorAction SilentlyContinue

$p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd 'preview-churn' -ExtraEnv @{ SHIYU_FAKE_BACKEND = '1' }
try {
    $deadline = (Get-Date).AddSeconds(120)
    while (-not (Test-Path $log) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    while ((Get-Date) -lt $deadline -and (Test-Path $log) -and (@(Select-String -Path $log -Pattern '^done').Count -eq 0)) {
        Start-Sleep -Milliseconds 500
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}

if (-not (Test-Path $log)) {
    Add-Check 'flow:churn-completes' 'FAIL' 'the command wrote no log within 120s'
    Add-Check 'flow:churn-originals-cap' 'FAIL' 'the command wrote no log within 120s'
    Add-Check 'perf:churn-workingset' 'FAIL' 'the command wrote no log within 120s'
    Add-Check 'perf:churn-handles' 'FAIL' 'the command wrote no log within 120s'
    return $script:Checks
}

function Field($Step, [string]$Key, [string]$Fallback) {
    if ($null -ne $Step -and $Step.ContainsKey($Key)) { return [string]$Step[$Key] }
    return $Fallback
}

function ConvertTo-InvariantDouble([string]$Text) {
    $value = 0.0
    if ([double]::TryParse($Text, [System.Globalization.NumberStyles]::Float,
        [System.Globalization.CultureInfo]::InvariantCulture, [ref]$value)) { return $value }
    return -1.0
}

function ConvertTo-InvariantInt([string]$Text) {
    $value = 0
    if ([int]::TryParse($Text, [System.Globalization.NumberStyles]::Integer,
        [System.Globalization.CultureInfo]::InvariantCulture, [ref]$value)) { return $value }
    return [int]::MinValue
}

$raw = @(Get-Content $log -Encoding UTF8)
$done = $raw.Count -gt 0 -and $raw[-1] -ceq 'done' -and @($raw -ceq 'done').Count -eq 1
$errored = $false
$errorLines = @()
$churnLines = @()
$cycleLines = @()
$summaryLines = @()
$churn = $null
foreach ($line in $raw) {
    if ($line -match '^error\|') { $errored = $true; $errorLines += $line }
    if ($line -match '^churn\|(.*)$') {
        $body = $Matches[1]
        $fields = @{}
        foreach ($pair in $body.Split('|')) {
            $kv = $pair.Split('=', 2)
            if ($kv.Count -eq 2) { $fields[$kv[0]] = $kv[1] }
        }
        $churnLines += $fields
        if ($fields.ContainsKey('cycle')) { $cycleLines += $fields }
        if ($fields.ContainsKey('cycles')) { $summaryLines += $fields; $churn = $fields }
    }
}

if ($null -eq $churn) {
    $rawChurn = if ($churnLines.Count -gt 0) { ($churnLines | ForEach-Object { ($_.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ',' }) -join ' ; ' } else { 'none' }
    Add-Check 'flow:churn-completes' 'FAIL' "no churn summary line with cycles (done=$done errorLine=$errored churn lines: $rawChurn)"
    Add-Check 'flow:churn-originals-cap' 'FAIL' 'no churn summary line'
    Add-Check 'perf:churn-workingset' 'FAIL' 'no churn summary line'
    Add-Check 'perf:churn-handles' 'FAIL' 'no churn summary line'
    return $script:Checks
}

# Collect every churn line that contradicts a completed 30-cycle run. Old builds
# emitted `churn|cycle=N|visible=False` before looping out, and seed drift logged
# `churn|cards=False`; both must fail even though the wrapper still appends done.
$badLines = @()
foreach ($entry in $churnLines) {
    if ($entry.ContainsKey('visible') -and $entry['visible'] -cne 'True') { $badLines += "visible=$($entry['visible'])" }
    if ($entry.ContainsKey('cards') -and $entry['cards'] -cne 'True') { $badLines += "cards=$($entry['cards'])" }
    if ($entry.ContainsKey('failedCycle') -and (ConvertTo-InvariantInt ([string]$entry['failedCycle'])) -ge 0) { $badLines += "failedCycle=$($entry['failedCycle'])" }
    if ($entry.ContainsKey('cycle') -and (Field $entry 'visible' 'missing') -cne 'True') { $badLines += "cycle=$(Field $entry 'cycle' '?') not visible=True" }
}
$badLines = @($badLines | Select-Object -Unique)

$cycles = ConvertTo-InvariantInt (Field $churn 'cycles' 'missing')
$cards = Field $churn 'cards' 'missing'
$visible = Field $churn 'visible' 'missing'
$failedCycleText = Field $churn 'failedCycle' 'missing'
$failedCycle = ConvertTo-InvariantInt $failedCycleText
$cycleCount = @($cycleLines).Count
$cycleCountOk = ($cycleCount -eq 0) -or ($cycleCount -eq 30 -and $cycleCount -eq $cycles)
$summaryCount = @($summaryLines).Count
$summaryCountOk = ($summaryCount -eq 1)
$hasCards = $churn.ContainsKey('cards')
$hasVisible = $churn.ContainsKey('visible')
$hasFailedCycle = $churn.ContainsKey('failedCycle')
$cardsOk = (-not $hasCards) -or ($cards -ceq 'True')
$visibleOk = (-not $hasVisible) -or ($visible -ceq 'True')
$failedOk = (-not $hasFailedCycle) -or ($failedCycle -lt 0)
$ok = $done -and (-not $errored) -and ($cycles -eq 30) -and $cardsOk -and $visibleOk -and
    $failedOk -and $cycleCountOk -and $summaryCountOk -and ($badLines.Count -eq 0)
$detail = "30 show/takedown cycles: done=$done errorLine=$errored summaries=$summaryCount cycles=$($cycles) cards=$cards visible=$visible failedCycle=$failedCycleText cycleLines=$cycleCount"
if ($errorLines.Count -gt 0) { $detail += "; errors: $($errorLines -join ' | ')" }
if ($badLines.Count -gt 0) { $detail += "; contradictory churn fields: $($badLines -join ', ')" }
if (-not $cycleCountOk) { $detail += "; cycle-line count mismatch (expected 0 or 30)" }
if (-not $summaryCountOk) { $detail += "; expected exactly one churn summary line" }
if (-not ($hasCards -and $hasVisible -and $hasFailedCycle)) {
    $detail += "; legacy summary without cards/visible/failedCycle (requires cycles=30 and no failed cycle lines)"
}
Add-Check 'flow:churn-completes' $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

if (-not $churn.ContainsKey('originals')) {
    Add-Check 'flow:churn-originals-cap' 'FAIL' 'churn summary lacks originals field'
} else {
    $originals = ConvertTo-InvariantDouble (Field $churn 'originals' '')
    $ok = ($originals -ge 0) -and ($originals -le 4)
    Add-Check 'flow:churn-originals-cap' $(if ($ok) { 'PASS' } else { 'FAIL' }) "original-decode cache holds: originals=$originals (cap 4)"
}

if (-not $churn.ContainsKey('wsDeltaMB')) {
    Add-Check 'perf:churn-workingset' 'FAIL' 'churn summary lacks wsDeltaMB field'
} else {
    $wsDelta = ConvertTo-InvariantDouble (Field $churn 'wsDeltaMB' '')
    $ok = ($wsDelta -ge 0) -and ($wsDelta -le 120)
    Add-Check 'perf:churn-workingset' $(if ($ok) { 'PASS' } else { 'FAIL' }) "working set grew ${wsDelta}MB ($(Field $churn 'wsBeforeMB' '?') -> $(Field $churn 'wsAfterMB' '?'))"
}

if (-not $churn.ContainsKey('handlesDelta')) {
    Add-Check 'perf:churn-handles' 'FAIL' 'churn summary lacks handlesDelta field'
} else {
    $handles = ConvertTo-InvariantDouble (Field $churn 'handlesDelta' '')
    $ok = ($handles -ge 0) -and ($handles -le 500)
    Add-Check 'perf:churn-handles' $(if ($ok) { 'PASS' } else { 'FAIL' }) "handles grew $handles ($(Field $churn 'handlesBefore' '?') -> +$handles)"
}

return $script:Checks
