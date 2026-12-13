# Real WPF render of 16k test stripes. No foreground input or real clipboard.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\preview-detail'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'preview-detail.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'preview-detail' -ExtraEnv @{
    SHIYU_FAKE_BACKEND = '1'
    SHIYU_PROBE_CLIPBOARD = '0'
}
try {
    $until = (Get-Date).AddSeconds(75)
    while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $until) {
        Start-Sleep -Milliseconds 250
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}
$lines = @(if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' })
foreach ($kind in 'tall','wide') {
    foreach ($part in 'Fit','Size','Viewport','Center','End','Start','Bounded','Reuse','Missing','Square','Reset','PendingReuse','Switch') {
        $key = "$kind$part"
        $ok = $lines -contains "$key=True" -and -not ($lines -match '^error=')
        $detail = @($lines -match "^(size\|kind=$kind|sample\|area=$key|error=|no log)") -join ', '
        Add-Check "flow:preview-detail-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) "$key $detail"
    }
}
return $script:Checks
