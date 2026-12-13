# Real WPF handoffs with in-memory model, clipboard and synthetic rows.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\editor-flow'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'editor-flow.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'editor-flow' -ExtraEnv @{
    SHIYU_FAKE_BACKEND = '1'
    SHIYU_PROBE_CLIPBOARD = '0'
}
try {
    $deadline = (Get-Date).AddSeconds(60)
    while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}
$lines = @(if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' })
$steps = @(
    'logSelectable','textNotDrag','rowDrag','logCopy','logKeys','logSelection','logWhitespace','logRaw','logMulti','logReset','logUnchanged',
    'historySelection','historyAnswer','historyUnchanged','pinned','pinIntact',
    'paired','pairRetained','pairCopy','pairSelection','pairStable','pairTail','pairInvalid','pairReplaced','whole','panelSelection','panelIntact',
    'pairYield','pairLatest','pairMidSelection','pairRemoved','pairCancelled',
    'streamRetained','streamSelection','lostRange','emptyRange','pairSpeech','plainSpeech',
    'readBack','follow','reverse','reverseIntact','noPaste','noStore'
)
foreach ($key in $steps) {
    $ok = $lines[-1] -eq 'done' -and ($lines -contains "$key=True") -and -not ($lines -match '^error=')
    $detail = @($lines -match "^($key=|error=|no log)") -join ', '
    Add-Check "flow:editor-flow-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) "$key $detail"
}
return $script:Checks
