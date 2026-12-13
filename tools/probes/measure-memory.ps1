# External idle control for probe-soak -Idle. Inspect only the child we start.
# No in-app sampling loop, no forced GC, no real clipboard, keys or foreground.
param(
    [string]$Exe = '',
    [ValidateRange(1,600)][int]$Minutes = 60,
    [switch]$Software,
    [string]$MetricsFile = '',
    [string]$EnvironmentTag = 'local'
)

. (Join-Path $PSScriptRoot 'lib.ps1')
. (Join-Path $PSScriptRoot 'resource-samples.ps1')
. (Join-Path $PSScriptRoot '..\benchmarks\metrics.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
$bin = Split-Path -Parent $Exe
$render = if ($Software) { 'software' } else { 'default' }
$session = New-PerfSession $Exe $render $EnvironmentTag
$dir = Join-Path $env:TEMP ('shiyu-probe-run\memory-' + $render + '-' + $session.run)
if (!$MetricsFile) { $MetricsFile = Join-Path $dir 'memory.metrics.jsonl' }
$recorded = $false
trap {
    if ($session -and !$recorded) {
        Write-PerfRows $MetricsFile @((New-PerfMissing $session 'idle.hour' 'external-17' 'INCOMPLETE'))
    }
    throw $_
}
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin $bin | Out-Null
$dispatch = Join-Path $dir 'dispatch.log'
$report = Join-Path $dir 'memory.jsonl'
Write-Host "External idle samples: $report"
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd '' -ExtraEnv @{
    SHIYU_SOFTWARE_RENDER = $(if ($Software) { '1' } else { '0' })
    SHIYU_PROBE_CLIPBOARD = '0'
    SHIYU_FAKE_BACKEND = '1'
}
try {
    $startup = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path $dispatch) -and $startup.Elapsed.TotalSeconds -lt 20) {
        if ($p.WaitForExit(100)) { throw 'probe exited during startup' }
    }
    if (-not (Test-Path $dispatch) -or -not (Select-String -Path $dispatch -Pattern '^cmd= isProbe=True shell=True' -Quiet)) {
        throw 'no debug probe ready marker'
    }
    if ($p.WaitForExit(800)) { throw 'probe exited before the initial sample' }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    for ($i = 0; $i -le $Minutes * 2; $i++) {
        $due = $i * 30000
        while (($wait = $due - $clock.ElapsedMilliseconds) -gt 0) {
            if ($p.WaitForExit([int]$wait)) { throw 'probe exited before the end of the run' }
        }
        $p.Refresh()
        if ($p.HasExited) { throw 'probe exited before sampling' }
        $elapsed = $clock.ElapsedMilliseconds
        if ([Math]::Abs($elapsed - $due) -gt 15000) { throw 'sample missed its 30-second interval' }
        $sample = [pscustomobject]@{
            index=$i; elapsedMs=$elapsed; utc=[DateTime]::UtcNow.ToString('o'); render=$render
            workingBytes=$p.WorkingSet64; privateBytes=$p.PrivateMemorySize64
            handles=$p.HandleCount; threads=$p.Threads.Count; cpuMs=[long]$p.TotalProcessorTime.TotalMilliseconds
        }
        $sample | ConvertTo-Json -Compress | Add-Content -LiteralPath $report -Encoding ASCII
        if ($i -eq 0 -or $i -eq $Minutes * 2 -or $i % 120 -eq 0) {
            Write-Host ("{0} min: WS {1:N1} MiB, private {2:N1} MiB, handles {3}, threads {4}, CPU {5} ms" -f `
                ($i / 2.0), ($sample.workingBytes / 1MB), ($sample.privateBytes / 1MB), $sample.handles, $sample.threads, $sample.cpuMs)
        }
    }
    $run = Read-ResourceRun $dir external $Minutes $render
    $run | Add-Member NoteProperty build $session.build
    $run | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $dir 'memory-summary.json') -Encoding UTF8
    $endpoint = $run.samples[[Math]::Min(120,$run.samples.Count-1)]
    $row = New-PerfMetric $session 'idle.hour' 'external-17' $endpoint.wsMiB ($endpoint.index + 1)
    Write-PerfRows $MetricsFile @($row)
    $recorded = $true
    $row | ConvertTo-Json -Compress
    if ($row.status -eq 'FAIL') { throw 'working set exceeded 120 MiB at one hour' }
    if ($row.status -eq 'SMOKE') { Write-Host 'SMOKE ONLY: no one-hour sample' }
} finally {
    Stop-ProbeApp $p
}
