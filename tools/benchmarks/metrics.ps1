# Windows PowerShell 5.1. Units, sample floors and limits live in the reader,
# not in the log producer. A smoke test is never a passing budget check.
. (Join-Path $PSScriptRoot '..\build-paths.ps1')

$script:PerfLimits = @{
    'tray.start.max'     = @('ms', 1500, 20)
    'bar.cold.p95'       = @('ms', 600, 20)
    'bar.first.p95'      = @('ms', 600, 20)
    'bar.released.p95'   = @('ms', 600, 20)
    'bar.hot.p95'        = @('ms', 150, 100)
    'capture.panel.p95'  = @('ms', 400, 20)
    'idle.hour'          = @('MiB', 120, 121)
    'stream.input.p95'   = @('ms', 50, 100)
    'stream.input.max'   = @('ms', 150, 100)
    'stream.ui.max'      = @('ms', 100, 1)
    'preview.wheel.p95'  = @('ms', 50, 40)
    'preview.wheel.max'  = @('ms', 150, 40)
}

function New-PerfSession([string]$Exe, [string]$Render, [string]$EnvironmentTag = 'local') {
    if ($EnvironmentTag -cnotmatch '^[a-zA-Z0-9_.-]{1,60}$' -or $Render -cnotin 'software','default') {
        throw 'invalid performance profile'
    }
    Assert-ShiyuProbeExe $Exe
    $bin = (Get-Item -LiteralPath $Exe).DirectoryName
    $hashes = foreach ($dll in 'Shiyu.App.dll','Shiyu.Core.dll','Shiyu.Windows.dll') {
        (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $bin $dll)).Hash
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $id = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($hashes -join ''))).Replace('-','') }
    finally { $sha.Dispose() }
    [pscustomobject]@{
        build = 'Debug-' + $id.Substring(0,16).ToLowerInvariant()
        run = [guid]::NewGuid().ToString('N')
        date = [DateTime]::UtcNow.ToString('o')
        environment = $EnvironmentTag
        render = $Render
    }
}

function New-PerfMetric($Session, [string]$Metric, [string]$Scenario, $Value, [int]$Samples, [string]$Missing = '') {
    $limit = $script:PerfLimits[$Metric]
    if (!$limit -or $Scenario -cnotmatch '^[a-zA-Z0-9_.-]{1,96}$') { throw 'invalid metric or scenario' }
    if ($Missing) {
        if ($Missing -cnotin 'SKIP','INCOMPLETE' -or $null -ne $Value -or $Samples -ne 0) { throw 'invalid missing data' }
        $status = $Missing
    } else {
        if ($Samples -le 0 -or ($Value -isnot [double] -and $Value -isnot [int] -and $Value -isnot [long] -and $Value -isnot [decimal]) -or
            [double]::IsNaN($Value) -or [double]::IsInfinity($Value) -or $Value -lt 0) { throw 'invalid measurement' }
        $status = if ($Samples -lt $limit[2]) { 'SMOKE' } elseif ($Value -gt $limit[1]) { 'FAIL' } else { 'PASS' }
    }
    [pscustomobject][ordered]@{
        schema = 1; metric = $Metric; value = $Value; unit = $limit[0]; budget = $limit[1]
        samples = $Samples; status = $status
        build = $Session.build; run = $Session.run; date = $Session.date
        environment = $Session.environment; render = $Session.render; scenario = $Scenario
    }
}

function New-PerfMissing($Session, [string]$Metric, [string]$Scenario, [string]$Reason) {
    New-PerfMetric $Session $Metric $Scenario $null 0 $Reason
}

function New-PerfDistribution($Session, [string]$Metric, [string]$Scenario, [double[]]$Values) {
    if (!$Values.Count -or $Metric -notmatch '\.(max|p95)$') { throw 'invalid distribution' }
    foreach ($ms in $Values) {
        if ([double]::IsNaN($ms) -or [double]::IsInfinity($ms) -or $ms -le 0) { throw 'invalid duration' }
    }
    $sorted = @($Values | Sort-Object)
    $index = if ($Metric.EndsWith('.max')) { $sorted.Count - 1 } else { [int][Math]::Ceiling($sorted.Count * .95) - 1 }
    New-PerfMetric $Session $Metric $Scenario $sorted[$index] $Values.Count
}

function New-PerfPair($Session, [string]$Prefix, [string]$Scenario, $Count, $P95, $Max, [bool]$Complete) {
    # A missing or malformed pass is not zero latency. A well-formed slow
    # pass remains a numeric failure so it is visible in the trend.
    $valid = $Complete -and "$Count" -match '^[1-9]\d*$' -and "$P95" -match '^\d+(\.\d+)?$' -and
        "$Max" -match '^\d+(\.\d+)?$' -and [double]$Max -ge [double]$P95
    if (!$valid) {
        New-PerfMissing $Session "$Prefix.p95" $Scenario 'INCOMPLETE'
        New-PerfMissing $Session "$Prefix.max" $Scenario 'INCOMPLETE'
        return
    }
    New-PerfMetric $Session "$Prefix.p95" $Scenario ([double]$P95) $Count
    New-PerfMetric $Session "$Prefix.max" $Scenario ([double]$Max) $Count
}

function Write-PerfRows([string]$Path, [object[]]$Rows) {
    if (!$Path -or !$Rows.Count) { throw 'missing output path or measurements' }
    $json = @($Rows | ForEach-Object { $_ | ConvertTo-Json -Depth 4 -Compress })
    $target = [IO.Path]::GetFullPath($Path)
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
    [IO.File]::AppendAllLines($target, [string[]]$json, (New-Object Text.UTF8Encoding($false)))
}
