# Cross-window contracts. No keystrokes, live clipboard, paste or model traffic.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\interactions'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'interactions.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'interactions' -ExtraEnv @{ SHIYU_FAKE_BACKEND = '1' }
try {
    $deadline = (Get-Date).AddSeconds(45)
    while (-not (Test-Path $log) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 250 }
} finally {
    if ($p) { Stop-ProbeApp $p }
}

$lines = if (Test-Path $log) { @(Get-Content $log -Encoding UTF8) } else { @('no log') }
$cases = [ordered]@{
    idleTray = 'unhovered row does not build a hidden set of buttons'
    trayHints = 'opening a tray with Ctrl held shows the correct actions without shifting the row'
    trayRebind = 'favouriting removes delete; a stale tray button cannot toggle the row again'
    trayProtection = 'the lock and delete action follow favourite and protection changes on the same row'
    trayLayout = 'changing the custom tray order cannot lose a new favourite or bypass deletion protection'
    digits = 'explicit search keeps first digit even after clearing'
    click = 'summon resets digit intent; clicking requests search'
    pending = 'Down flushes pending search before selecting'
    ime = 'composition owns Esc; empty composition update hands keys back'
    imeFilter = 'unfinished composition pauses search; ending it applies only the final text'
    libraryPending = 'history Down flushes pending search before selecting'
    searchOrder = 'bar and grouped history agree on pin, exact text, recency and tied timestamps'
    searchFields = 'one query matches a note, text and source in both windows'
    searchHints = 'both visible rows highlight each hit while the original entry remains unchanged'
    pinEscape = 'pinned preview does not swallow bar Esc'
    repeatDelete = 'holding D does not delete the following rows'
    draftDelete = 'bar delete cannot silently discard a pinned draft'
    undo = 'ordinary feedback preserves undo; restored row is visible'
    imageUndo = 'undo restores a thumbnail and its OCR hit under the active query after original cleanup'
    ocrCache = 'bar copies restored words without the original image into an in-memory sink'
    ocrLatest = 'only the latest read can copy; a late result cannot bump usage'
    ocrSkipped = 'refused clipboard write reports no copy and does not count as usage'
    ocrHidden = 'filtering out a pending image prevents a late copy'
    intersection = 'library and bar agree on group plus favourite plus query'
    rename = 'both filters survive rename and display the new name'
    hidden = 'hiding a group removes just that filter in both windows'
    empty = 'empty group is still a valid filter'
    removed = 'deleting a group leaves other filters intact'
    fileStatus = 'directory and missing file have distinct existence verdicts and frozen icons'
    fileIcons = 'preview and bar agree on folder and extension icons after background checks'
    fileRelease = 'a dismissed file preview releases the card and file rows'
    retarget = 'showing a text preview while the old card fades preserves the new body'
    textRelease = 'a dismissed text preview releases the card and previous text'
    cardBodies = 'recycled rows construct only the active text, image or files body'
}

# Run-level gate (audit probes01-F005). The App logs one name=True/False line
# per contract and appends error=<type>:<site> when the scenario throws; there is
# no done marker. An error after every key was recorded true must still fail the
# run, and so must a missing, truncated or malformed log. Individual rows keep
# their own result so a single False is still attributable.
$logExists = Test-Path $log
$expected = @($cases.Keys)
$errorLines = @($lines | Where-Object { $_ -match '^error=' })
$malformed = @($lines | Where-Object {
    $_ -notmatch '^error=' -and $_ -notmatch '^[A-Za-z][A-Za-z0-9]*=(True|False)$'
})
$badKeys = @()
foreach ($key in $expected) {
    $hits = @($lines | Where-Object { $_ -ceq "$key=True" -or $_ -ceq "$key=False" })
    if ($hits.Count -ne 1) { $badKeys += "$key($($hits.Count))" }
}
$runOk = $logExists -and ($lines.Count -gt 0) -and ($errorLines.Count -eq 0) -and
    ($malformed.Count -eq 0) -and ($badKeys.Count -eq 0)
$runDetail = "log=$logExists lines=$($lines.Count) errors=$($errorLines.Count) malformed=$($malformed.Count) missingOrDuplicateKeys=$($badKeys.Count)"
if ($errorLines.Count -gt 0) { $runDetail += "; errors: $($errorLines -join ' | ')" }
if ($malformed.Count -gt 0) { $runDetail += "; malformed: $($malformed[0])" }
if ($badKeys.Count -gt 0) { $runDetail += "; keys: $($badKeys -join ', ')" }
Add-Check 'flow:interactions-run' $(if ($runOk) { 'PASS' } else { 'FAIL' }) $runDetail

foreach ($key in $cases.Keys) {
    $ok = $lines -ccontains "$key=True"
    $detail = if ($ok) { $cases[$key] } else { "$($cases[$key]): $($lines -join ', ')" }
    Add-Check "flow:interactions-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail
}
return $script:Checks
