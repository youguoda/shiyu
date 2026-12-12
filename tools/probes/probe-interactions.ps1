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

$lines = if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' }
$cases = [ordered]@{
    digits = 'explicit search keeps first digit even after clearing'
    click = 'summon resets digit intent; clicking requests search'
    pending = 'Down flushes pending search before selecting'
    ime = 'composition owns Esc; empty composition update hands keys back'
    libraryPending = 'history Down flushes pending search before selecting'
    pinEscape = 'pinned preview does not swallow bar Esc'
    repeatDelete = 'holding D does not delete the following rows'
    draftDelete = 'bar delete cannot silently discard a pinned draft'
    undo = 'ordinary feedback preserves undo; restored row is visible'
    intersection = 'library and bar agree on group plus favourite plus query'
    rename = 'both filters survive rename and display the new name'
    hidden = 'hiding a group removes just that filter in both windows'
    empty = 'empty group is still a valid filter'
    removed = 'deleting a group leaves other filters intact'
}
foreach ($key in $cases.Keys) {
    $ok = $lines -contains "$key=True"
    $detail = if ($ok) { $cases[$key] } else { "$($cases[$key]): $($lines -join ', ')" }
    Add-Check "flow:interactions-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail
}
return $script:Checks
