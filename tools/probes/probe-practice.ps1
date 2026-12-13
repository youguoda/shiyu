# First run and replay. In-memory training DB, synthetic settings and hotkeys.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\practice'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'practice.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'practice' -ExtraEnv @{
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
    Add-Check 'flow:practice-run' 'FAIL' ("incomplete: " + ($lines -join ', '))
}
foreach ($step in 'start','busy','fit','wrong','arrow','empty','escape','number','click',
    'ime','clipboard','keyEscape','short','serviceEscape',
    'disclose','reveal','return','preselect','untouched','failed','retry','stale','save',
    'free','active','collision','narrow','completed','skip','replay','readOnly','sameFile',
    'record','cancelKey','isolated') {
    $ok = ($lines -contains "$step=True") -and @($lines -match "^$step=").Count -eq 1
    Add-Check "flow:practice-$step" $(if ($ok) { 'PASS' } else { 'FAIL' }) "local guide: $step"
}
return $script:Checks
