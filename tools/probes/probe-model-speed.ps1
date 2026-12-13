# An in-memory HTTP handler is installed before showing the settings window.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\model-speed'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'model-speed.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'model-speed' -ExtraEnv @{
    SHIYU_FAKE_BACKEND = '1'
    SHIYU_PROBE_CLIPBOARD = '0'
}
try {
    $deadline = (Get-Date).AddSeconds(40)
    while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}
$lines = @(if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' })
$complete = $lines[-1] -eq 'done' -and -not ($lines -match '^error=')
foreach ($key in 'confirm','dismiss','render','cold','repeat','limited','stop','late','unrelated','page','edit','close',
    'statusVisible','statusExpiry','statusHidden','statusReturn','statusClosed','noRequest') {
    $ok = $complete -and $lines -contains "$key=True"
    $detail = @($lines -match "^($key=|error=|no log)") -join ', '
    Add-Check "flow:model-speed-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) "$key $detail"
}
return $script:Checks
