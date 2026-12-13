# Synthetic grouped history; no clipboard, model, global keys or system changes.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\library-layout'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'library-layout.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'library-layout' -ExtraEnv @{ SHIYU_FAKE_BACKEND = '1'; SHIYU_PROBE_CLIPBOARD = '0' }
try {
    $until = (Get-Date).AddSeconds(100)
    while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $until) {
        Start-Sleep -Milliseconds 250
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}
$lines = if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' }
foreach ($key in 'pages', 'groups', 'sticky', 'resize', 'selection', 'undo', 'ocr', 'clean', 'oneBatch', 'keepOrder', 'otherWriter', 'closed') {
    $ok = $lines -contains "$key=True"
    Add-Check "flow:library-layout-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) ($lines -join ', ')
}
return $script:Checks
