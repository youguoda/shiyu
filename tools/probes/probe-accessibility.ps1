# WPF peers and simulated preference snapshots. No desktop input or OS writes.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\accessibility'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'accessibility.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'accessibility' -ExtraEnv @{
    SHIYU_FAKE_BACKEND = '1'
    SHIYU_PROBE_CLIPBOARD = '0'
}
try {
    $deadline = (Get-Date).AddSeconds(60)
    while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 250
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}
$lines = @(if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' })
if ($lines[-1] -ne 'done' -or ($lines -match '^error=')) {
    Add-Check 'flow:accessibility-run' 'FAIL' ("incomplete: " + (($lines -match '^error=') -join ', '))
    return $script:Checks
}
function Check-Access([string]$key) {
    $ok = ($lines -ccontains "$key=True") -and @($lines -cmatch ('^' + [regex]::Escape($key) + '=')).Count -eq 1
    Add-Check "flow:accessibility-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) "accessibility: $key"
}
foreach ($surface in 'Bar','Preview','Panel','ReverseInput','Library','Settings') {
    Check-Access "names.${surface}Window"
}
foreach ($theme in 'black','white') {
    foreach ($test in 'opaque','group','ink','pair','focus','draft','selection') { Check-Access "$theme.$test" }
}
foreach ($test in 'history','mixed','normal','addAll','removeLabel','removeAll','unpinned','pinned','alert','title','closed','reopen','restore',
    'live','noStale','coalesce','started','stopBar','instantBar','stopPreview','recycled','busyOff','busyOn',
    'narrow','opposite','pinAll','unpinAll','follow','recolor','message21','message26','message794','empty','normalSelection',
    'stopFade','stopTray','stopPulse','instantTray','instantBadge','instantHide','instantMove','durations','resume','once','isolated') {
    Check-Access $test
}
return $script:Checks
