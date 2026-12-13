# Debug only: real SelectionCapture and WPF, memory copy/restore, fake model.
# Run 0 pays first construction. It is logged separately from the warm P95.
param(
    [string]$Exe = '',
    [ValidateRange(1,100)][int]$Runs = 100,
    [switch]$Software,
    [string]$MetricsFile = '',
    [string]$EnvironmentTag = 'local'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
. (Join-Path $PSScriptRoot 'latency.ps1')
. (Join-Path $PSScriptRoot '..\benchmarks\metrics.ps1')
if (!$Exe) { $Exe = Get-DefaultProbeExe }
$render = if ($Software) { 'software' } else { 'default' }
$session = New-PerfSession $Exe $render $EnvironmentTag
$dir = Join-Path $env:TEMP ("shiyu-probe-run\capture-panel-" + $session.run)
if (!$MetricsFile) { $MetricsFile = Join-Path $dir 'capture.metrics.jsonl' }
$profile = if ($Runs -eq 100) { 'memory-wpf' } else { "memory-wpf-n$Runs" }
Write-Host "Raw: $dir; metrics: $MetricsFile"
try {
    & (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
    $point = Invoke-LatencyProbe $Exe 'capture-panel' $Runs $render $dir
    Write-Host "First panel (excluded): $($point.warmup) ms"
    $row = New-PerfDistribution $session 'capture.panel.p95' $profile $point.times
} catch {
    Write-PerfRows $MetricsFile @((New-PerfMissing $session 'capture.panel.p95' $profile 'INCOMPLETE'))
    throw
}
Write-PerfRows $MetricsFile @($row)
$row | ConvertTo-Json -Compress
if ($row.status -eq 'FAIL') { throw 'capture to panel P95 over budget' }
