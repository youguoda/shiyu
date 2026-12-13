# Clipboard pause with an isolated clock, in-memory history and no clipboard listener.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\recording'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'recording.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'recording' -ExtraEnv @{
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
    Add-Check 'flow:recording-run' 'FAIL' ("incomplete: " + ($lines -join ', '))
}
foreach ($step in 'active','fit','consistent','accessible','empty','log','early','wake','search',
    'manual','resume','filter','timer','closed','badgeDismiss','badgeLate','badgeAgain','untouched',
    'batch','concurrent','retainedRow','retiredAction','released','unbound','hiddenLayout','lateReload','reopenLayout',
    'fresh','fullPage','nextPage','detached') {
    $ok = ($lines -contains "$step=True") -and @($lines -match "^$step=").Count -eq 1
    Add-Check "flow:recording-$step" $(if ($ok) { 'PASS' } else { 'FAIL' }) "recording pause: $step"
}
return $script:Checks
