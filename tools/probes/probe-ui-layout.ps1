# Six WPF surfaces, two app themes, all five font levels. No desktop input.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\ui-layout'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'ui-layout.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'ui-layout' -ExtraEnv @{
    SHIYU_FAKE_BACKEND = '1'
    SHIYU_PROBE_CLIPBOARD = '0'
}
try {
    $deadline = (Get-Date).AddSeconds(90)
    while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 250
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}
$lines = @(if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' })
if ($lines[-1] -ne 'done' -or ($lines -match '^error=')) {
    Add-Check 'flow:layout-run' 'FAIL' ("incomplete: " + (($lines -match '^error=') -join ', '))
}
function Check-Layout([string]$key) {
    $ok = ($lines -ccontains "$key=True") -and @($lines -cmatch ('^' + [regex]::Escape($key) + '=')).Count -eq 1
    Add-Check "flow:layout-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) "layout: $key"
}
foreach ($palette in 'Light','Dark') {
    foreach ($size in 14,16,18,20,22) {
        foreach ($case in 'theme','sample','bar','filters','preview','panel','panelHeading',
            'reverse','reverseActions','library','logNames') {
            Check-Layout "$palette$size.$case"
        }
    }
}
foreach ($case in 'history','stacked','errorFits','wide','dialog','safeFocus','escape','panelLong','panelError',
    'word','fallbackPanel','fallbackReverse','longTag','caps','scroll','failedSize','retrySize','failedToggle','failedChoice','follow',
    'commandFocus','commandEnter','commandTab','commandBack','previewFocus','draftGuard','draftEscape',
    'barFocus','barTab','barButton','barBack','logButton','panelShort','pendingEscape',
    'reverseLong','reverseTall','draft','keep','untouched') {
    Check-Layout $case
}
return $script:Checks
