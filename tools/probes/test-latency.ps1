# Offline fixtures for the process and panel timing readers. ASCII / PS 5.1.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'latency.ps1')
$start = 'start|pid=102|tray=375.123|rows=17|render=Default|tier=2'
$first = 'bar|phase=first|fromTray=315.001|show=263.000|layout=33.000|total=296.000'
$next = 'bar|phase=released|fromTray=911.000|show=21.000|layout=42.123|total=63.123'
$warm = 'panel|run=0|capture=16.000|show=310.000|total=326.000|restored=True'
$item = 'panel|run=1|capture=17.201|show=7.801|total=25.002|restored=True'
function Reject([string]$name, [string[]]$lines, [string]$cmd='cold-start') {
    $bad = $false
    try { Read-Latency $lines $cmd 102 'default' 1 | Out-Null } catch { $bad = $true }
    if (!$bad) { throw "FAIL $name" }
    Write-Host "PASS $name"
}
$result = Read-Latency @($start,$first,$next,'done') 'cold-start' 102 'default' 1
if ([Math]::Abs($result.cold - 690.124) -gt .0001 -or $result.released -ne 63.123 -or
    $result.first -ne 296 -or $result.tray -ne 375.123) { throw 'incorrect cold intervals' }
Write-Host 'PASS distinct cold intervals'
$launch = 'launch|instance=10.000|settings=50.000|messages=5.000|prepare=2.000|theme=70.000|storeJoin=0.200|shell=5.000|pipeline=20.000|tray=15.000|modules=6.000|services=3.000|dispatch=10.001'
$library = 'library|duration=63.000|overlap=62.000'
$bar = 'first|window=4.000|xaml=52.000|construct=10.000|session=1.000|facets=1.000|page=3.000|reload=8.000|placement=1.000|handle=100.000|place=5.000|show=45.000|activate=1.000|focus=29.000|select=1.000|hint=2.000|ready=33.000'
$window = 'first-window|source=170.000|attached=177.000|activated=225.000|inputStart=232.000|inputEnd=259.000|loaded=270.000|measure=35.000|arrange=4.000|renderWork=12.000|loadedWork=2.000|inputWork=1.000'
$detail = Read-ColdPhases @($bar,$launch,$library,$window) $result
if ($detail.library -ne 63 -or $detail.overlap -ne 62 -or $detail.storeJoin -ne .2 -or
    $detail.handle -ne 100 -or $detail.focus -ne 29 -or $detail.select -ne 1 -or $detail.hint -ne 2 -or
    $detail.beforeSource -ne 90 -or $detail.attach -ne 7 -or $detail.inputRoute -ne 27 -or
    $detail.measure -ne 35 -or $detail.inputWork -ne 1) { throw 'incorrect cold breakdown' }
Write-Host 'PASS overlapping library time counted once'
function RejectPhase([string]$name, [string[]]$lines, [string[]]$events=@($window)) {
    $bad = $false
    try { Read-ColdPhases ($lines + $events) $result | Out-Null } catch { $bad = $true }
    if (!$bad) { throw "FAIL $name" }
    Write-Host "PASS $name"
}
RejectPhase 'absent library' @($bar,$launch)
RejectPhase 'duplicate launch' @($bar,$launch,$library,$launch)
RejectPhase 'overlap longer than open' @($bar,$launch,$library.Replace('62.000','64.000'))
RejectPhase 'overlap longer than theme' @($bar,$launch.Replace('70.000','60.000'),$library)
RejectPhase 'worker outside startup' @($bar,$launch,$library.Replace('62.000','58.000'))
RejectPhase 'unaccounted dispatch time' @($bar,$launch.Replace('10.001','10.101'),$library)
RejectPhase 'incorrect first total' @($bar.Replace('100.000','101.000'),$launch,$library)
RejectPhase 'missing label' @($bar.Replace('xaml','other'),$launch,$library)
RejectPhase 'invalid phase' @($bar,$launch.Replace('0.200','NaN'),$library)
RejectPhase 'pre-tray impossible' @($bar,$launch.Replace('50.000','500.000'),$library)
$valid = @($bar,$launch,$library)
RejectPhase 'no window evidence' $valid @()
RejectPhase 'duplicate window' $valid @($window,$window)
RejectPhase 'source before handle' $valid $window.Replace('170.000','79.000')
RejectPhase 'attach after handle' $valid $window.Replace('177.000','181.000')
RejectPhase 'focus out of order' $valid $window.Replace('232.000','260.000')
RejectPhase 'input after idle' $valid $window.Replace('259.000','300.000')
RejectPhase 'missing activation' $valid $window.Replace('225.000','0.000')
RejectPhase 'load after idle' $valid $window.Replace('270.000','300.000')
RejectPhase 'impossible dispatch' $valid $window.Replace('12.000','32.000')
RejectPhase 'swapped idle and hints' @($bar.Replace('hint=2.000|ready=33.000','hint=3.000|ready=32.000'),$launch,$library)
$result = Read-Latency @($start,$warm,$item,'done') 'capture-panel' 102 'default' 1
if ($result.times.Count -ne 1 -or $result.times[0] -ne 25.002 -or $result.warmup -ne 326) { throw 'included warmup' }
Write-Host 'PASS panel warmup excluded'
Reject 'stale process' @($start.Replace('102','103'),$first,$next,'done')
Reject 'render mismatch' @($start.Replace('Default','SoftwareOnly'),$first,$next,'done')
Reject 'wrong row count' @($start.Replace('rows=17','rows=1'),$first,$next,'done')
Reject 'missing second release' @($start,$first,'done')
Reject 'out of order' @($start,$next,$first,'done')
Reject 'overlapping phases' @($start,$first,$next.Replace('911.000','350.000'),'done')
Reject 'misleading total' @($start,$first.Replace('296.000','91.000'),$next,'done')
Reject 'nonfinite' @($start.Replace('375.123','NaN'),$first,$next,'done')
Reject 'exception followed by done' @($start,$first,$next,'error|type=IOException','done')
Reject 'truncated panel' @($start,$warm,$item) 'capture-panel'
Reject 'duplicate run' @($start,$warm,$warm,'done') 'capture-panel'
Reject 'restore failed' @($start,$warm,$item.Replace('True','False'),'done') 'capture-panel'
Reject 'panel omitted polling' @($start,$warm,$item.Replace('17.201','0.000').Replace('25.002','7.801'),'done') 'capture-panel'
