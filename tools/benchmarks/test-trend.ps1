# Offline tests: no application, foreground, network or pre-existing history.
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('shiyu-trend-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
try {
    . (Join-Path $PSScriptRoot 'metrics.ps1')
    $file = Join-Path $root 'measurements.jsonl'
    $report = Join-Path $root 'trend.html'
    $trend = Join-Path $PSScriptRoot 'trend.ps1'
    function Check([string]$name, [bool]$ok) {
        if (!$ok) { throw "FAIL $name" }
        Write-Host "PASS $name"
    }
    function Reject([string]$name, [scriptblock]$action) {
        $bad = $false
        try { & $action | Out-Null } catch { $bad = $true }
        Check $name $bad
    }
    function Run([string]$name, [int]$code, [string[]]$expected) {
        $result = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $trend -Path $file -Html $report
        $actual = $LASTEXITCODE
        if ($actual -ne $code) { throw "$name exit $actual expected $code : $result" }
        foreach ($token in $expected) {
            if (!(($result -join "`n").Contains($token))) { throw "$name missing $token : $result" }
        }
        Write-Host "PASS $name"
    }
    # No executable code: exercise the pre-launch check on marker-only files.
    $exe = Join-Path $root 'Shiyu.App.exe'
    $app = Join-Path $root 'Shiyu.App.dll'
    'fixture' | Set-Content -LiteralPath $exe -Encoding ASCII
    'release' | Set-Content -LiteralPath $app -Encoding ASCII
    Reject 'release marker absent' { Assert-ShiyuProbeExe $exe }
    'RunProbeCommand' | Set-Content -LiteralPath $app -Encoding ASCII
    Assert-ShiyuProbeExe $exe
    Check 'debug marker accepted' $true
    Reject 'not an app host' { Assert-ShiyuProbeExe $app }
    $session = [pscustomobject]@{
        build='Debug-0123456789abcdef'; render='default'; environment='fixture'
        date='2026-12-12T00:00:00.0000000Z'; run=[guid]::NewGuid().ToString('N')
    }
    $cold = @(1..20 | ForEach-Object { [double]$_ })
    $cold[19] = 2000
    $row = New-PerfDistribution $session 'bar.cold.p95' 'wpf-17' $cold
    Check 'nearest rank' ($row.value -eq 19 -and $row.samples -eq 20 -and $row.status -eq 'PASS')
    Check 'startup uses maximum' ((New-PerfDistribution $session 'tray.start.max' 'seed-17' $cold).status -eq 'FAIL')
    Check 'short timing is smoke only' ((New-PerfDistribution $session 'bar.hot.p95' 'wpf-light' $cold).status -eq 'SMOKE')
    Check 'budget boundary' ((New-PerfMetric $session 'bar.hot.p95' 'wpf-light' 150 100).status -eq 'PASS')
    Check 'over budget even before red band' ((New-PerfMetric $session 'bar.hot.p95' 'wpf-light' 150.001 100).status -eq 'FAIL')
    Reject 'nonfinite sample' { New-PerfDistribution $session 'bar.cold.p95' 'wpf-17' @(1,[double]::NaN) }
    Reject 'missing measurement' { New-PerfDistribution $session 'bar.cold.p95' 'wpf-17' @() }
    Reject 'negative duration' { New-PerfMetric $session 'bar.hot.p95' 'wpf-light' -1 100 }
    Reject 'unknown metric' { New-PerfMetric $session 'unknown' 'wpf-light' 1 100 }
    Reject 'bad scenario label' { New-PerfMetric $session 'bar.hot.p95' '<body>' 1 100 }
    $pair = @(New-PerfPair $session 'preview.wheel' 'local-smallFrames-120' 120 54 103 $true)
    Check 'slow observation keeps its value' ($pair.Count -eq 2 -and $pair[0].status -eq 'FAIL' -and $pair[0].value -eq 54 -and $pair[1].status -eq 'PASS')
    $pair = @(New-PerfPair $session 'stream.input' 'whole' 100 34 20 $true)
    Check 'reversed quantiles are incomplete' ($pair.Count -eq 2 -and $pair[0].status -eq 'INCOMPLETE' -and $null -eq $pair[1].value)
    Check 'one-hour floor is 121 samples' ((New-PerfMetric $session 'idle.hour' 'external-17' 80 120).status -eq 'SMOKE')
    Check 'one-hour limit is strict' ((New-PerfMetric $session 'idle.hour' 'external-17' 120.0001 121).status -eq 'FAIL')
    Check 'a single input ping cannot pass' ((New-PerfMetric $session 'stream.input.p95' 'whole' 2 1).status -eq 'SMOKE')
    Check 'longest operation follows the 100 ms UI budget' ((New-PerfMetric $session 'stream.ui.max' 'whole' 100.01 1).status -eq 'FAIL')

    Run 'no input' 2 'INVALID'
    foreach ($n in 31..1) {
        $session.run = [guid]::NewGuid().ToString('N')
        $session.date = [DateTime]::SpecifyKind(([datetime]'2026-01-01').AddDays($n), 'Utc').ToString('o')
        $session.build = 'Debug-' + $n.ToString('x16')
        Write-PerfRows $file @((New-PerfMetric $session 'bar.hot.p95' 'wpf-light' ($n + 80) 100))
    }
    Run 'newest thirty, not file order' 0 @('n=30','latest=111','PASS')
    Check 'plot written' ((Get-Content $report -Raw -Encoding UTF8).Contains('<svg'))
    $session.date = '2026-03-01T00:00:00.0000000Z'
    $session.run = [guid]::NewGuid().ToString('N')
    Write-PerfRows $file @((New-PerfMetric $session 'bar.hot.p95' 'wpf-light' 30 1))
    Run 'smoke cannot replace a full measurement' 2 @('SMOKE','latest=111')
    $session.render = 'software'
    $session.run = [guid]::NewGuid().ToString('N')
    Write-PerfRows $file @((New-PerfMetric $session 'bar.hot.p95' 'wpf-light' 165.1 100))
    Run 'render modes separate and severe budget regression fails' 1 @('RED','software','latest=111','latest=165.1')
    $session.run = [guid]::NewGuid().ToString('N')
    $session.date = '2026-03-02T00:00:00.0000000Z'
    $incomplete = New-PerfMissing $session 'bar.hot.p95' 'wpf-light' 'INCOMPLETE'
    Write-PerfRows $file @($incomplete)
    Run 'latest failure is not a zero sample' 1 @('INCOMPLETE','latest=165.1')
    Write-PerfRows $file @($incomplete)
    Run 'duplicate observation' 2 'INVALID'
    $bad = $row.PSObject.Copy()
    $bad.status = 'PASS'
    $bad.value = 9999
    $bad | ConvertTo-Json -Compress | Set-Content $file -Encoding ASCII
    Run 'misleading summary' 2 'INVALID'
    $row.budget = 100000
    $row | ConvertTo-Json -Compress | Set-Content $file -Encoding ASCII
    Run 'changing the budget in the log is invalid' 2 'INVALID'
    '{' | Set-Content $file -Encoding ASCII
    Run 'partial json line' 2 'INVALID'
    $session.run = [guid]::NewGuid().ToString('N')
    (New-PerfMissing $session 'bar.hot.p95' 'desktop' 'SKIP') | ConvertTo-Json -Compress | Set-Content $file -Encoding ASCII
    Run 'skip is not success' 2 'SKIP'
    foreach ($field in 'scenario','environment','metric','schema','budget','value','status','render','build','date','run','unit') {
        $copy = $bad.PSObject.Copy()
        $copy.value = 70
        $copy.$field = @($copy.$field)
        $copy | ConvertTo-Json -Compress | Set-Content $file -Encoding ASCII
        Run "reject nonscalar $field" 2 'INVALID'
    }
    $session.run = [guid]::NewGuid().ToString('N')
    $session.date = '2026-04-01T00:00:00.0000000Z'
    (New-PerfMetric $session 'bar.hot.p95' 'wpf-light' 180 100) | ConvertTo-Json -Compress | Set-Content $file -Encoding ASCII
    $session.run = [guid]::NewGuid().ToString('N')
    $session.date = '2026-04-02T00:00:00.0000000Z'
    Write-PerfRows $file @((New-PerfMetric $session 'bar.hot.p95' 'wpf-light' 80 100))
    Run 'one good retry cannot hide a slow run on this build' 1 @('FAIL RED','latest=80','worst=180')
    $session.build = 'Debug-1234567890abcdef'
    $session.run = [guid]::NewGuid().ToString('N')
    $session.date = '2026-04-03T00:00:00.0000000Z'
    Write-PerfRows $file @((New-PerfMetric $session 'bar.hot.p95' 'wpf-light' 70 100))
    Run 'old build failures stay plotted without failing a new build' 0 @('PASS','n=3','worst=70')
}
finally { Remove-Item -LiteralPath $root -Recurse -Force }
