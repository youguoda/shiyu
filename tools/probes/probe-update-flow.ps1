# Real WPF update window, memory HTTP handler, ephemeral signing fixture.
# Apply only text files in a fresh synthetic library. No process handoff.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if (!$Exe) { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP ("shiyu-probe-run\update-flow-" + [guid]::NewGuid().ToString('N'))
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'update-flow.log'
$process = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'update-flow' -ExtraEnv @{
    SHIYU_PROBE_CLIPBOARD = '0'
    SHIYU_FAKE_BACKEND = '1'
    SHIYU_UPDATE_API = 'https://fixture.invalid'
}
try {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $log) -and $clock.Elapsed.TotalSeconds -lt 45) {
        if ($process.WaitForExit(150)) { break }
    }
} finally {
    Stop-ProbeApp $process
}
$lines = @(if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Encoding UTF8 } else { 'no log' })
$steps = 'version','manifest','offline','missing','wrong','partial','reopen','closeReady','handoff','applied','data'
$complete = $lines[-1] -ceq 'done' -and $lines.Count -eq $steps.Count + 1 -and !($lines -match '^error=')
foreach ($name in $steps) {
    $ok = $complete -and @($lines -ceq "$name=True").Count -eq 1
    $detail = @($lines -match "^($name=|error=|no log)") -join ', '
    Add-Check "flow:update-$name" $(if ($ok) { 'PASS' } else { 'FAIL' }) "$name complete=$complete $detail log=$log"
}
return $script:Checks
