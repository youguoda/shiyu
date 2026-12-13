# WPF shortcut reference and real menu data with an in-memory registrar.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if (!$Exe) { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP ('shiyu-probe-run\shortcuts-' + [guid]::NewGuid().ToString('N'))
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'shortcuts.log'
$child = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'shortcuts' -ExtraEnv @{
    SHIYU_PROBE_CLIPBOARD = '0'
    SHIYU_FAKE_BACKEND = '1'
}
try {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path $log) -and $clock.Elapsed.TotalSeconds -lt 45) {
        if ($child.WaitForExit(150)) { break }
    }
} finally { Stop-ProbeApp $child }
$lines = @(if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' })
$steps = 'unverified','defaults','busy','editors','changed','rollback','canonical','start','surfaces','keys640','fit640','keys880','fit880',
    'history','historyModified','historyCopy','log','logModified','logCopy','original','contextKeys','groupKey',
    'modified','image','files','plain','rich','reverse','reverseButton','intent'
$complete = $lines.Count -eq $steps.Count + 1 -and $lines[-1] -ceq 'done' -and !($lines -match '^error=')
foreach ($name in $steps) {
    $ok = $complete -and @($lines -ceq "$name=True").Count -eq 1
    $detail = @($lines -match "^($name=|error=|no log)") -join ', '
    Add-Check "flow:shortcuts-$name" $(if ($ok) { 'PASS' } else { 'FAIL' }) "$name complete=$complete $detail"
}
return $script:Checks
