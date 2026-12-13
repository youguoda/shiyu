# Fresh Debug processes. One bar, four endpoints. No OS hotkey or paste.
param(
    [string]$Exe = '',
    [ValidateRange(1,100)][int]$Runs = 20,
    [switch]$Software,
    [string]$MetricsFile = '',
    [string]$EnvironmentTag = 'local'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
. (Join-Path $PSScriptRoot 'latency.ps1')
. (Join-Path $PSScriptRoot '..\benchmarks\metrics.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
$render = if ($Software) { 'software' } else { 'default' }
$session = New-PerfSession $Exe $render $EnvironmentTag
$root = Join-Path $env:TEMP ("shiyu-probe-run\cold-" + $session.run)
if (!$MetricsFile) { $MetricsFile = Join-Path $root 'cold.metrics.jsonl' }
Write-Host "Raw: $root; metrics: $MetricsFile"
$metrics = [ordered]@{ tray='tray.start.max'; cold='bar.cold.p95'; first='bar.first.p95'; released='bar.released.p95' }
$profile = if ($Runs -eq 20) { 'wpf-17' } else { "wpf-17-n$Runs" }
try {
    $seed = Join-Path $root 'seed'
    & (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $seed -AppBin (Split-Path -Parent $Exe) | Out-Null
    $samples = @(foreach ($i in 1..$Runs) {
        # Restore the same settings, data, hints and cache state for every
        # launch. Image paths point at the read-only seed within our root.
        $dir = Join-Path $root "run-$i"
        Copy-Item -LiteralPath $seed -Destination $dir -Recurse
        $point = Invoke-LatencyProbe $Exe 'cold-start' 1 $render $dir
        $lines = @(Get-Content -LiteralPath (Join-Path $dir 'phases.log') -Encoding UTF8)
        $point | Add-Member -NotePropertyName phases -NotePropertyValue (Read-ColdPhases $lines $point)
        if ($i -eq 1) { $tier = $point.tier }
        if ($tier -ne $point.tier) { throw 'render tier changed while sampling' }
        $point
    })
    if ($samples.Count -ne $Runs) { throw 'incomplete launch series' }
    # Descriptive only. Do not sum percentiles, subtract the overlap from
    # the measured wall time, or substitute phases for readiness checks.
    $summary = [ordered]@{}
    foreach ($phase in $samples[0].phases.PSObject.Properties.Name) {
        $sorted = @($samples | ForEach-Object { $_.phases.$phase } | Sort-Object)
        $summary[$phase] = $sorted[[int][Math]::Ceiling(.5 * $Runs) - 1]
    }
    Write-Host ('Phase medians (ms): ' + ($summary | ConvertTo-Json -Compress))
    $rows = @(foreach ($key in $metrics.Keys) {
        New-PerfDistribution $session $metrics[$key] $profile @($samples | ForEach-Object { $_.$key })
    })
} catch {
    Write-PerfRows $MetricsFile @(foreach ($name in $metrics.Values) { New-PerfMissing $session $name $profile 'INCOMPLETE' })
    throw
}
Write-PerfRows $MetricsFile $rows
$rows | ForEach-Object { $_ | ConvertTo-Json -Compress }
if ($rows.status -contains 'FAIL') { throw 'cold latency over budget' }
