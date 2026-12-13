# Validate saved time series without starting any application. PowerShell 5.1.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'resource-samples.ps1')
$dir = Join-Path $env:TEMP ('shiyu-resource-test-' + [guid]::NewGuid().ToString('N'))
$log = Join-Path $dir 'soak.log'
$memory = Join-Path $dir 'memory.jsonl'
$events = Join-Path $dir 'logs\shiyu-20261213.log'
$stamp = '2026-12-13T01:00:00.000+08:00'
function Check([string]$name, [bool]$ok) {
    if (!$ok) { throw "FAIL $name" }
    Write-Host "PASS $name"
}
function Reject([string]$name, [scriptblock]$run, [string]$reason) {
    $failure = ''
    try { & $run | Out-Null } catch { $failure = $_.Exception.Message }
    Check "$name ($failure)" ($failure -match $reason)
}
function Copies([int]$minutes, [long]$final = 120MB) {
    "soak|load=copies|render=default|minutes=$minutes"
    for ($i = 0; $i -le 2*$minutes; $i++) {
        $ws = if ($i -eq 2*$minutes) { $final } else { 100MB }
        "sample|index=$i|ms=$($i*30000)|ws=$ws|priv=12582912|gc=2000000|cpuMs=$($i*10)|handles=420|threads=11|gdi=17|user=6|entries=$(17+3*$i)|text=$i|image=$i|files=$i"
    }
    'done'
}
function Read-Copies([string[]]$lines) {
    $lines | Set-Content $log -Encoding ASCII
    Read-ResourceRun $dir copies 1 default
}
function Read-External([string[]]$lines) {
    $lines | Set-Content $memory -Encoding ASCII
    Read-ResourceRun $dir external 1 default
}
function CopyEvents([int]$count) {
    $start = [DateTimeOffset]::Parse($stamp)
    for ($i=0; $i -lt $count; $i++) {
        $time = $start.AddSeconds(10*$i).ToString('yyyy-MM-ddTHH:mm:ss.fffzzz',[cultureinfo]::InvariantCulture)
        "$time info ClipboardRecorded kind=$($i%3)"
    }
}
try {
    New-Item -ItemType Directory -Path (Split-Path $events) | Out-Null
    "$stamp info RetentionSwept removed=0" | Set-Content $events -Encoding ASCII
    $idle = @(
        'sample|tag=start|t=0.000|ws=80|priv=19|gc=1|cpuMs=300|handles=445|entries=17'
        'sample|tag=c1|t=0.500|ws=83|priv=21|gc=2|cpuMs=305|handles=455|entries=17'
        'sample|tag=end|t=1.000|ws=81|priv=20|gc=2|cpuMs=320|handles=450|entries=17'
        'done'
    )
    $idle | Set-Content $log -Encoding ASCII
    $run = Read-ResourceRun $dir idle 1 default -Legacy
    Check 'old idle evidence stays explicitly legacy' ($run.legacy -and $run.samples.Count -eq 3 -and $run.cpuDeltaMs -eq 20)
    Reject 'old log cannot qualify as a new sample' { Read-ResourceRun $dir idle 1 default } 'header'
    ($idle -replace 'c1\|','c2|') | Set-Content $log -Encoding ASCII
    Reject 'skipped old idle index' { Read-ResourceRun $dir idle 1 default -Legacy } 'index'

    $external = @(foreach ($i in 0..2) {
        [pscustomobject]@{ index=$i; elapsedMs=30000*$i; utc=([datetime]'2026-02-01').ToUniversalTime().AddSeconds(30*$i).ToString('o')
            render='default'; workingBytes=80MB; privateBytes=20MB; handles=415; threads=11; cpuMs=301+$i } | ConvertTo-Json -Compress
    })
    $run = Read-External $external
    Check 'short external run stays smoke' ($run.status -eq 'SMOKE' -and $run.samples[2].wsMiB -eq 80)
    Reject 'repeated external index' { Read-External ($external -replace '"index":1','"index":0') } 'index'
    Reject 'wrong renderer' { Read-External ($external -replace 'default','software') } 'render'
    Reject 'zero threads' { Read-External ($external -replace '"threads":11','"threads":0') } 'threads'
    Reject 'numeric string' { Read-External ($external -replace '"threads":11','"threads":"11"') } 'threads'
    Reject 'nonmonotonic CPU' { Read-External ($external -replace '"cpuMs":302','"cpuMs":299') } 'CPU'
    Reject 'late start' { Read-External ($external -replace '"elapsedMs":0','"elapsedMs":14500') } 'start'
    Reject 'short final interval' { Read-External ($external -replace '"elapsedMs":60000','"elapsedMs":59900') } 'duration'
    Reject 'clock jump' { Read-External ($external -replace ':30\.0000000Z',':00.0000000Z') } 'clock'
    $hour = @(foreach ($i in 0..120) {
        [pscustomobject]@{ index=$i; elapsedMs=30000*$i; utc=([datetime]'2026-02-01').ToUniversalTime().AddSeconds(30*$i).ToString('o')
            render='default'; workingBytes=120MB; privateBytes=20MB; handles=500-$i; threads=11; cpuMs=300+$i } | ConvertTo-Json -Compress
    })
    $hour | Set-Content $memory -Encoding ASCII
    $run = Read-ResourceRun $dir external 60 default
    Check 'one hour exact threshold and interval extrema' ($run.status -eq 'PASS' -and $run.hourly.Count -eq 1 -and
        $run.hourly[0].handlesMin -eq 380 -and $run.hourly[0].handlesMax -eq 500 -and $run.cpuDeltaMs -eq 120)
    $hour[-1] = $hour[-1].Replace('125829120','125829121')
    $hour | Set-Content $memory -Encoding ASCII
    Check 'external endpoint one byte over limit' ((Read-ResourceRun $dir external 60 default).status -eq 'FAIL')
    $hour[120] = $hour[119]
    $hour | Set-Content $memory -Encoding ASCII
    Reject 'duplicate last minute in full series' { Read-ResourceRun $dir external 60 default } 'index'
    Reject 'missing log' { Read-Copies (Copies 1) } 'recorded'
    $trace = @(CopyEvents 6)
    $trace | Set-Content $events -Encoding ASCII
    $short = @(Copies 1)
    $run = Read-Copies $short
    Check 'short cycle is not a 24 hour pass' ($run.status -eq 'SMOKE' -and $run.samples[-1].gdi -eq 17 -and $run.recorded -eq 6)
    Reject 'wrong load' { Read-Copies ($short -replace 'load=copies','load=idle') } 'header'
    Reject 'one sample missing' { Read-Copies @($short[0],$short[1],$short[3],$short[4]) } 'count'
    Reject 'error followed by done' { Read-Copies ($short[0..3] + 'error|type=IOException' + 'done') } 'count|error'
    Reject 'duplicate tick' { Read-Copies ($short -replace 'index=1\|','index=0|') } 'index'
    Reject 'no GUI evidence' { Read-Copies ($short -replace 'gdi=17','gdi=0') } 'GUI'
    Reject 'time gap' { Read-Copies ($short -replace 'ms=30000','ms=48000') } 'slot'
    Reject 'wrong initial library' { Read-Copies ($short -replace 'entries=17','entries=19') } 'seed'
    Reject 'one type lost' { Read-Copies ($short -replace 'image=1','image=0') } 'load'
    Reject 'fewer rows on disk' { Read-Copies ($short -replace 'entries=23','entries=22') } 'load'
    $trace[0,2,1,3,4,5] | Set-Content $events -Encoding ASCII
    Reject 'wrong order despite equal counts' { Read-Copies $short } 'order'
    ($trace -replace '01:00:20','01:00:26') | Set-Content $events -Encoding ASCII
    Reject 'late image despite correct totals' { Read-Copies $short } 'cadence'
    $trace[0..2] | Set-Content ($events + '.1') -Encoding ASCII
    $trace[3..5] | Set-Content $events -Encoding ASCII
    Check 'rotation reads the older segment first' ((Read-Copies $short).recorded -eq 6)
    "$stamp error ClipboardImageFailed" | Set-Content ($events + '.1') -Encoding ASCII
    Reject 'rotated error counts' { Read-Copies $short } 'error'
    Remove-Item -LiteralPath ($events + '.1')
    Remove-Item -LiteralPath $events
    Reject 'no application log cannot prove zero errors' { Read-External $external } 'log'
    CopyEvents 8640 | Set-Content $events -Encoding ASCII
    $full = @(Copies 1440)
    $full | Set-Content $log -Encoding ASCII
    $run = Read-ResourceRun $dir copies 1440 default
    Check '24 hours exactly 20 percent is in budget' ($run.status -eq 'PASS' -and $run.hourly.Count -eq 24 -and $run.recorded -eq 8640)
    $full[-2] = $full[-2].Replace('ws=125829120','ws=125829121')
    $full | Set-Content $log -Encoding ASCII
    $run = Read-ResourceRun $dir copies 1440 default
    Check 'one byte over 20 percent fails' ($run.status -eq 'FAIL')
    $full[120] = $full[120].Replace('ms=3570000','ms=3579500')
    $full[121] = $full[121].Replace('ms=3600000','ms=3590500')
    $full | Set-Content $log -Encoding ASCII
    Reject 'time slots valid but gap too small' { Read-ResourceRun $dir copies 1440 default } 'gap'
}
finally { Remove-Item -LiteralPath $dir -Recurse -Force }
