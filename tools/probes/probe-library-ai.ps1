# Isolated SQLite library, in-memory model and routed button events. No paste.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\library-ai'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'library-ai.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'library-ai' -ExtraEnv @{ SHIYU_FAKE_BACKEND = '1'; SHIYU_PROBE_CLIPBOARD = '0' }
try {
    $until = (Get-Date).AddSeconds(50)
    while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $until) {
        Start-Sleep -Milliseconds 250
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}

$lines = if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' }
$cases = [ordered]@{
    beforeSend = 'only a second click sends the eligible items'
    dismissSend = 'Escape invalidates even an already queued confirmation'
    unconfigured = 'without a model the menu is disabled and the detail pane offers setup'
    configured = 'setting up a model restores the actions without reopening the library'
    reviewSelection = 'a previous selection cannot confirm the next request'
    reviewTarget = 'changing the model invalidates approval'
    reviewLanguage = 'a new target language cancels pending batch confirmation'
    reviewRules = 'changed exclusions are checked before sending'
    reviewAllSkipped = 'no eligible entries: no request and no approval'
    reviewDeleted = 'a stale list row cannot submit a deleted source'
    menuReview = 'the actual narrow-window More menu also requires review'
    reviewPage = 'switching tabs invalidates a pending confirmation'
    broken = 'an interrupted answer stays selectable but cannot be saved as complete'
    streamRange = 'a selection made during a history answer survives subsequent output'
    reviewBatch = 'narrow batch review shows target, order, counts and skips before sending'
    reviewOrder = 'reloading the list preserves the selected send order'
    retryReview = 'retry selects only failed originals and requires confirmation again'
    retryOnly = 'no duplicate translation of the already successful item'
    retryPage = 'an original beyond page one can be retried after a batch reload'
    optIn = 'a suggestion never writes tags on its own'
    changed = 'selection changed: a queued click cannot tag the new or the old selection'
    restored = 'reselecting the same source enables explicit acceptance without a second request'
    mixed = 'only eligible entries are sent and tagged; app and content exclusions both hold'
    count = 'a pre-existing tag is not counted twice; reload preserves the selection'
    replaced = 'another run cancels the previous request and late suggestions do not replace the current result'
    stale = 'a button from an old run cannot tag the current sources'
    buttonKey = 'Enter on a result button cannot copy the row behind it'
    stop = 'narrow result offers stop; the partial answer is copyable but cannot be saved as complete'
    narrow = 'closing the result restores the narrow list layout'
    batch = 'a visible batch cancellation stops the next request and refuses a late write'
    batchTimeout = 'a backend deadline reports a timeout, releases the controls and does not save a result'
    close = 'closing the result cancels the request'
    exit = 'closing the history window cancels the request'
}
foreach ($key in $cases.Keys) {
    $ok = ($lines -contains "$key=True") -and -not ($lines -match '^error=')
    $detail = if ($ok) { $cases[$key] } else { "$($cases[$key]): $($lines -join ', ')" }
    Add-Check "flow:library-ai-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail
}
return $script:Checks
