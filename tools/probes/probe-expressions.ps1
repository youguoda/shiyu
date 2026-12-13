# Local bilingual reuse. Synthetic rows, in-memory translation and paste ports.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\expressions'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'expressions.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'expressions' -ExtraEnv @{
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
$steps = @(
    'partial','explicit','panelFit','saved','bar','enter','delivery','barFilter','barTerms',
    'library','draft','edit','offline','ime','lookupModified','copyTerm','copySource','return',
    'tab','reverseFit','reverseSave','recent','localFit','stale','quiet','noLog',
    'shortLookup','shortReturn','logNoAuto','logSave','forget'
)
foreach ($key in $steps) {
    $ok = $lines[-1] -eq 'done' -and ($lines -contains "$key=True") -and -not ($lines -match '^error=')
    $detail = @($lines -match "^($key=|error=|no log)") -join ', '
    Add-Check "flow:expressions-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) "$key $detail"
}
return $script:Checks
