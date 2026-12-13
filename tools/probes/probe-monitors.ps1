# Move isolated, non-activating windows only. Do not change display settings.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\monitors'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'monitors.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'monitors' -ExtraEnv @{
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
if ($lines[-1] -ne 'done' -or ($lines -match '^error=') -or $lines[0] -notmatch '^screens=([1-9]\d*)$') {
    Add-Check 'flow:monitors-run' 'FAIL' ("incomplete: " + (($lines -match '^error=') -join ', '))
    return $script:Checks
}
$n = [int]$Matches[1]
function Check-Monitor([string]$key) {
    $ok = ($lines -ccontains "$key=True") -and @($lines -cmatch ('^' + [regex]::Escape($key) + '=')).Count -eq 1
    Add-Check "flow:monitors-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) "geometry: $key"
}
for ($i = 0; $i -le $n; $i++) {
    foreach ($case in 'bar','panel','badge','reverse','barSize','preferred','badgeOffset','reverseWidth','panelWidth',
        'origin','reflow','drop','wheel','square','preview','oneToOne','draft','off','strip','expand','stacked','unstack','restart') {
        Check-Monitor "visit$i.$case"
    }
}
Check-Monitor 'isolated'
if ($n -lt 2) { Add-Check 'flow:monitors-cross' 'SKIP' 'Needs multiple monitors' }
if ($lines -notcontains 'mixed=True') { Add-Check 'flow:monitors-mixed' 'SKIP' 'Needs different display scales' }
return $script:Checks
