# test-probe-signal.ps1 - synthetic-log fixtures for the probe assertion gates.
#
# Runs the real probe scripts in a throwaway TEMP sandbox with stub lib.ps1 and
# seed.ps1: Start-ProbeApp only copies a fixture into the data directory, so no
# app, UI, clipboard, or real probe is ever launched. Covers the audit gates:
#   probe-ocr.ps1              zero-sample latency must FAIL (probes01-F003)
#   probe-preview-churn.ps1    visible=False / cards=False / cycle mismatch must
#                              FAIL despite done (probes01-F004)
#   probe-interactions.ps1     run-level error/completion gate (probes01-F005)
#   probe-practice.ps1         already fails closed via flow:practice-run
#   probe-library-layout.ps1   already fails closed via clean=False
#   probe-preview-workbench.ps1 missing step/field evidence must FAIL, not PASS
#                              for the negative defect checks (probes02-F003)
#   probe-retention.ps1        honest image signals (row kept, original cleared)
#                              required for flow:retention-images
#
# ASCII only (see lib.ps1 header).

$ErrorActionPreference = 'Stop'

$sourceDir = $PSScriptRoot
$oldTemp = $env:TEMP
$root = Join-Path ([System.IO.Path]::GetTempPath()) ('shiyu-probe-signal-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $root | Out-Null
$script:PassCount = 0
$script:FailCount = 0

function Assert-True([string]$Case, [bool]$Condition, [string]$Detail = '') {
    if ($Condition) {
        $script:PassCount++
        Write-Host "PASS $Case"
    } else {
        $script:FailCount++
        Write-Host "FAIL $Case - $Detail"
    }
}

function Expect-Row($Rows, [string]$Name, [string]$Status, [string]$DetailLike = '', [string]$Case = '') {
    if ($Case -eq '') { $Case = "$Name -> $Status" }
    $hits = @($Rows | Where-Object { $_.Check -eq $Name })
    if ($hits.Count -ne 1) {
        Assert-True $Case $false "expected one row named $Name, found $($hits.Count); rows: $(($Rows | ForEach-Object { $_.Check + '=' + $_.Status }) -join ', ')"
        return
    }
    $row = $hits[0]
    $ok = ($row.Status -eq $Status) -and ($DetailLike -eq '' -or $row.Detail -like $DetailLike)
    Assert-True $Case $ok "expected $Status '$DetailLike', got $($row.Status) '$($row.Detail)'"
}

function Expect-RowCount($Rows, [int]$Count, [string]$Case) {
    Assert-True $Case (@($Rows).Count -eq $Count) "expected $Count rows, got $(@($Rows).Count)"
}

function Expect-NoRow($Rows, [string]$Name, [string]$Case) {
    $hits = @($Rows | Where-Object { $_.Check -eq $Name })
    Assert-True $Case ($hits.Count -eq 0) "expected no row named $Name, found $($hits.Count)"
}

function Fixture([string[]]$Lines) {
    return ($Lines -join "`n")
}

$stubLib = @'
$ErrorActionPreference = 'Stop'
$script:SignalNow = [datetime]::Parse('2026-01-01T00:00:00', [System.Globalization.CultureInfo]::InvariantCulture)
function Get-Date {
    $script:SignalNow = $script:SignalNow.AddSeconds(50)
    return $script:SignalNow
}
if (-not $script:Checks) { $script:Checks = New-Object System.Collections.ArrayList }
function Reset-Checks { $script:Checks = New-Object System.Collections.ArrayList }
function Add-Check([string]$Name, [string]$Status, [string]$Detail) {
    $null = $script:Checks.Add([pscustomobject]@{ Check = $Name; Status = $Status; Detail = $Detail })
}
function Get-DefaultProbeExe { return (Join-Path $PSScriptRoot 'dummy.exe') }
function Test-UserPresent { return $false }
function Start-ProbeApp {
    param([string]$Exe, [string]$DataDir, [string]$Cmd = '', [string]$Item = '', [string]$Text = '', [hashtable]$ExtraEnv = @{})
    $dir = $env:SHIYU_SIGNAL_FIXTURE_DIR
    if ($dir) {
        $fixture = Join-Path $dir ($Cmd + '.log')
        if (Test-Path -LiteralPath $fixture) {
            New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
            Copy-Item -LiteralPath $fixture -Destination (Join-Path $DataDir ($Cmd + '.log')) -Force
        }
    }
    return $null
}
function Stop-ProbeApp($Process) { }
function Read-ProbeLog([string]$Path) {
    $lines = @{}
    if (-not (Test-Path $Path)) { return $lines }
    foreach ($line in Get-Content $Path -Encoding UTF8) {
        if ($line -match '^(\w+)\|(.*)$') {
            $fields = @{}
            foreach ($pair in $Matches[2].Split('|')) {
                $kv = $pair.Split('=', 2)
                if ($kv.Count -eq 2) { $fields[$kv[0]] = $kv[1] }
            }
            $lines[$Matches[1]] = $fields
        }
    }
    return $lines
}
'@

$stubSeed = "param([string]`$DataDir = '', [string]`$AppBin = '')"

function New-Sandbox([string]$Probe, [string[]]$ExtraFiles = @()) {
    $dir = Join-Path $root ('sb-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    Copy-Item -LiteralPath (Join-Path $sourceDir $Probe) -Destination (Join-Path $dir $Probe)
    foreach ($extra in $ExtraFiles) {
        Copy-Item -LiteralPath (Join-Path $sourceDir $extra) -Destination (Join-Path $dir $extra)
    }
    Set-Content -LiteralPath (Join-Path $dir 'lib.ps1') -Value $stubLib -Encoding ASCII
    Set-Content -LiteralPath (Join-Path $dir 'seed.ps1') -Value $stubSeed -Encoding ASCII
    return $dir
}

function Invoke-ProbeScript {
    param([string]$Sandbox, [string]$Script, [hashtable]$Parameters = @{}, [hashtable]$Fixtures = @{})
    $fixtureDir = Join-Path $root ('fx-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force -Path $fixtureDir | Out-Null
    foreach ($name in $Fixtures.Keys) {
        Set-Content -LiteralPath (Join-Path $fixtureDir $name) -Value $Fixtures[$name] -Encoding ASCII
    }
    $env:SHIYU_SIGNAL_FIXTURE_DIR = $fixtureDir
    try {
        $exe = Join-Path $Sandbox 'dummy.exe'
        $rows = @(& (Join-Path $Sandbox $Script) -Exe $exe @Parameters)
    } finally {
        Remove-Item Env:SHIYU_SIGNAL_FIXTURE_DIR -ErrorAction SilentlyContinue
    }
    return ,$rows
}

try {
    $sandboxTemp = Join-Path $root 'temp'
    New-Item -ItemType Directory -Force -Path $sandboxTemp | Out-Null
    $env:TEMP = $sandboxTemp

    # --- probe-ocr.ps1 -------------------------------------------------------
    $ocr = New-Sandbox 'probe-ocr.ps1'
    $rows = Invoke-ProbeScript $ocr 'probe-ocr.ps1' -Fixtures @{ 'ocr.log' = (Fixture @(
        'real|available=True|ok=True|ms=59', 'latency|pings=5|max=0.9', 'done')) }
    Expect-Row $rows 'flow:ocr-reads-the-image' 'PASS' '' 'ocr good: image read PASS'
    Expect-Row $rows 'flow:ocr-keeps-ui-responsive' 'PASS' '*longest wait 0.9 ms*' 'ocr good: responsive PASS'
    Expect-RowCount $rows 2 'ocr good: two checks'

    $rows = Invoke-ProbeScript $ocr 'probe-ocr.ps1' -Fixtures @{ 'ocr.log' = (Fixture @(
        'real|available=True|ok=True|ms=59', 'latency|pings=0|max=0', 'done')) }
    Expect-Row $rows 'flow:ocr-keeps-ui-responsive' 'FAIL' '*no input-priority samples*' 'ocr zero-sample: responsive FAIL'
    Expect-Row $rows 'flow:ocr-reads-the-image' 'PASS' '' 'ocr zero-sample: image read still PASS'

    $rows = Invoke-ProbeScript $ocr 'probe-ocr.ps1' -Fixtures @{ 'ocr.log' = (Fixture @(
        'real|available=True|ok=True|ms=59', 'done')) }
    Expect-Row $rows 'flow:ocr-keeps-ui-responsive' 'FAIL' '*no latency line*' 'ocr no latency line: FAIL'

    $rows = Invoke-ProbeScript $ocr 'probe-ocr.ps1' -Fixtures @{ 'ocr.log' = (Fixture @(
        'real|available=True|ok=True|ms=59', 'latency|max=0.9', 'done')) }
    Expect-Row $rows 'flow:ocr-keeps-ui-responsive' 'FAIL' '*pings=missing*' 'ocr missing pings: FAIL'

    $rows = Invoke-ProbeScript $ocr 'probe-ocr.ps1' -Fixtures @{ 'ocr.log' = (Fixture @(
        'real|available=True|ok=True|ms=59', 'latency|pings=3|max=150.0', 'done')) }
    Expect-Row $rows 'flow:ocr-keeps-ui-responsive' 'FAIL' '*exceeds bound 150*' 'ocr slow: FAIL'

    $rows = Invoke-ProbeScript $ocr 'probe-ocr.ps1' -Fixtures @{ 'ocr.log' = (Fixture @(
        'real|available=True|ok=True|ms=59', 'latency|pings=3|max=abc', 'done')) }
    Expect-Row $rows 'flow:ocr-keeps-ui-responsive' 'FAIL' '*invalid latency measurement*' 'ocr non-numeric max: FAIL'

    $rows = Invoke-ProbeScript $ocr 'probe-ocr.ps1' -Fixtures @{ 'ocr.log' = (Fixture @(
        'error|type=Boom', 'done')) }
    Expect-Row $rows 'flow:ocr-reads-the-image' 'FAIL' '*the command threw Boom*' 'ocr error: read FAIL'
    Expect-Row $rows 'flow:ocr-keeps-ui-responsive' 'FAIL' '*no latency samples*' 'ocr error: responsive FAIL'

    $rows = Invoke-ProbeScript $ocr 'probe-ocr.ps1' -Fixtures @{ 'ocr.log' = (Fixture @(
        'real|available=True|ok=True|ms=59', 'latency|pings=5|max=0.9')) }
    Expect-Row $rows 'flow:ocr-keeps-ui-responsive' 'FAIL' '*log incomplete*' 'ocr missing done: responsive FAIL'

    $rows = Invoke-ProbeScript $ocr 'probe-ocr.ps1'
    Expect-Row $rows 'flow:ocr-reads-the-image' 'FAIL' '*no log*' 'ocr no log: read FAIL'
    Expect-Row $rows 'flow:ocr-keeps-ui-responsive' 'FAIL' '*no log*' 'ocr no log: responsive FAIL'

    # --- probe-preview-churn.ps1 ---------------------------------------------
    $churn = New-Sandbox 'probe-preview-churn.ps1'
    $churnMetrics = 'wsBeforeMB=100|wsAfterMB=105|wsDeltaMB=5|gcBeforeMB=10|gcAfterMB=10|handlesBefore=200|handlesDelta=3|originals=2'
    $goodChurn = "churn|cycles=30|cards=True|visible=True|failedCycle=-1|$churnMetrics"
    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1' -Fixtures @{ 'preview-churn.log' = (Fixture @(
        $goodChurn, 'done')) }
    Expect-Row $rows 'flow:churn-completes' 'PASS' '*cycles=30*' 'churn good: completes PASS'
    Expect-Row $rows 'flow:churn-originals-cap' 'PASS' '*originals=2*' 'churn good: originals PASS'
    Expect-Row $rows 'perf:churn-workingset' 'PASS' '*grew 5MB*' 'churn good: workingset PASS'
    Expect-Row $rows 'perf:churn-handles' 'PASS' '*grew 3*' 'churn good: handles PASS'

    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1' -Fixtures @{ 'preview-churn.log' = (Fixture @(
        "churn|cycles=30|$churnMetrics", 'done')) }
    Expect-Row $rows 'flow:churn-completes' 'PASS' '*legacy summary*' 'churn legacy good: completes PASS'

    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1' -Fixtures @{ 'preview-churn.log' = (Fixture @(
        'churn|cycle=7|visible=False', "churn|cycles=30|$churnMetrics", 'done')) }
    Expect-Row $rows 'flow:churn-completes' 'FAIL' '*contradictory churn fields*' 'churn legacy visible=False + done: FAIL'
    Expect-Row $rows 'flow:churn-originals-cap' 'PASS' '' 'churn legacy visible=False: metrics still parsed'

    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1' -Fixtures @{ 'preview-churn.log' = (Fixture @(
        "churn|cycles=7|cards=True|visible=False|failedCycle=7|$churnMetrics",
        'error|churn-visible|cycle=7', 'done')) }
    Expect-Row $rows 'flow:churn-completes' 'FAIL' '*visible=False*' 'churn new visible=False: FAIL'
    Expect-Row $rows 'flow:churn-completes' 'FAIL' '*churn-visible*' 'churn error line reported'

    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1' -Fixtures @{ 'preview-churn.log' = (Fixture @(
        'churn|cycles=0|cards=False|visible=False|failedCycle=-1',
        'error|churn-cards|text=True|image=False|files=True', 'done')) }
    Expect-Row $rows 'flow:churn-completes' 'FAIL' '*cards=False*' 'churn seed drift cards=False: FAIL'
    Expect-Row $rows 'flow:churn-originals-cap' 'FAIL' '*lacks originals field*' 'churn seed drift: originals FAIL'
    Expect-Row $rows 'perf:churn-workingset' 'FAIL' '*lacks wsDeltaMB field*' 'churn seed drift: workingset FAIL'
    Expect-Row $rows 'perf:churn-handles' 'FAIL' '*lacks handlesDelta field*' 'churn seed drift: handles FAIL'

    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1' -Fixtures @{ 'preview-churn.log' = (Fixture @(
        "churn|cycles=29|cards=True|visible=True|failedCycle=-1|$churnMetrics", 'done')) }
    Expect-Row $rows 'flow:churn-completes' 'FAIL' '*cycles=29*' 'churn cycles mismatch: FAIL'

    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1' -Fixtures @{ 'preview-churn.log' = (Fixture @(
        "churn|cycles=30|cards=True|visible=False|failedCycle=-1|$churnMetrics", 'done')) }
    Expect-Row $rows 'flow:churn-completes' 'FAIL' '*visible=False*' 'churn visible=False summary: FAIL'

    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1' -Fixtures @{ 'preview-churn.log' = (Fixture @(
        $goodChurn)) }
    Expect-Row $rows 'flow:churn-completes' 'FAIL' '*done=False*' 'churn missing done: FAIL'

    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1' -Fixtures @{ 'preview-churn.log' = (Fixture @(
        $goodChurn, 'error|type=Boom', 'done')) }
    Expect-Row $rows 'flow:churn-completes' 'FAIL' '*errorLine=True*' 'churn error line: FAIL'

    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1'
    Expect-Row $rows 'flow:churn-completes' 'FAIL' '*no log*' 'churn no log: completes FAIL'
    Expect-Row $rows 'flow:churn-originals-cap' 'FAIL' '*no log*' 'churn no log: originals FAIL'
    Expect-Row $rows 'perf:churn-workingset' 'FAIL' '*no log*' 'churn no log: workingset FAIL'
    Expect-Row $rows 'perf:churn-handles' 'FAIL' '*no log*' 'churn no log: handles FAIL'

    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1' -Fixtures @{ 'preview-churn.log' = (Fixture @(
        'churn|cycles=30|cards=True|visible=True|failedCycle=-1', 'done')) }
    Expect-Row $rows 'flow:churn-completes' 'PASS' '' 'churn summary without metrics: completes PASS'
    Expect-Row $rows 'flow:churn-originals-cap' 'FAIL' '*lacks originals field*' 'churn missing originals: FAIL'

    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1' -Fixtures @{ 'preview-churn.log' = (Fixture @(
        $goodChurn, $goodChurn, 'done')) }
    Expect-Row $rows 'flow:churn-completes' 'FAIL' '*summaries=2*' 'churn duplicate summary: FAIL'

    $cycleLines = @(0..28 | ForEach-Object { "churn|cycle=$_|visible=True" })
    $rows = Invoke-ProbeScript $churn 'probe-preview-churn.ps1' -Fixtures @{ 'preview-churn.log' = (Fixture @(
        ($cycleLines + @($goodChurn, 'done')))) }
    Expect-Row $rows 'flow:churn-completes' 'FAIL' '*cycle-line count mismatch*' 'churn cycle-line mismatch: FAIL'

    # --- probe-interactions.ps1 ----------------------------------------------
    $interactionKeys = @('idleTray', 'trayHints', 'trayRebind', 'trayProtection', 'trayLayout',
        'digits', 'click', 'pending', 'ime', 'imeFilter', 'libraryPending', 'searchOrder', 'searchFields',
        'searchHints', 'pinEscape', 'repeatDelete', 'draftDelete', 'undo', 'imageUndo', 'ocrCache',
        'ocrLatest', 'ocrSkipped', 'ocrHidden', 'intersection', 'rename', 'hidden', 'empty', 'removed',
        'fileStatus', 'fileIcons', 'fileRelease', 'retarget', 'textRelease', 'cardBodies')
    $interactions = New-Sandbox 'probe-interactions.ps1'
    $interactionGood = @($interactionKeys | ForEach-Object { "$_=True" })
    $rows = Invoke-ProbeScript $interactions 'probe-interactions.ps1' -Fixtures @{ 'interactions.log' = (Fixture $interactionGood) }
    Expect-Row $rows 'flow:interactions-run' 'PASS' '' 'interactions good: run gate PASS'
    Expect-Row $rows 'flow:interactions-idleTray' 'PASS' '' 'interactions good: key PASS'
    Expect-RowCount $rows 35 'interactions good: 34 keys + run gate'

    $rows = Invoke-ProbeScript $interactions 'probe-interactions.ps1' -Fixtures @{ 'interactions.log' = (Fixture ($interactionGood + @('error=InvalidOperationException:ProbeInteractions'))) }
    Expect-Row $rows 'flow:interactions-run' 'FAIL' '*errors=1*' 'interactions error after all keys: run FAIL'
    Expect-Row $rows 'flow:interactions-cardBodies' 'PASS' '' 'interactions error: earlier key row retained'
    Assert-True 'interactions error: report contains a FAIL' (@($rows | Where-Object { $_.Status -eq 'FAIL' }).Count -ge 1)

    $missingOne = @($interactionGood | Where-Object { $_ -ne 'undo=True' })
    $rows = Invoke-ProbeScript $interactions 'probe-interactions.ps1' -Fixtures @{ 'interactions.log' = (Fixture $missingOne) }
    Expect-Row $rows 'flow:interactions-run' 'FAIL' '*missingOrDuplicateKeys=1*' 'interactions missing key: run FAIL'
    Expect-Row $rows 'flow:interactions-undo' 'FAIL' '' 'interactions missing key: undo FAIL'

    $rows = Invoke-ProbeScript $interactions 'probe-interactions.ps1' -Fixtures @{ 'interactions.log' = (Fixture ($interactionGood + @('undo=True'))) }
    Expect-Row $rows 'flow:interactions-run' 'FAIL' '*missingOrDuplicateKeys=1*' 'interactions duplicate key: run FAIL'

    $rows = Invoke-ProbeScript $interactions 'probe-interactions.ps1' -Fixtures @{ 'interactions.log' = (Fixture ($interactionGood + @('garbage line'))) }
    Expect-Row $rows 'flow:interactions-run' 'FAIL' '*malformed=1*' 'interactions malformed line: run FAIL'

    $falseOne = @($interactionGood | ForEach-Object { if ($_ -eq 'idleTray=True') { 'idleTray=False' } else { $_ } })
    $rows = Invoke-ProbeScript $interactions 'probe-interactions.ps1' -Fixtures @{ 'interactions.log' = (Fixture $falseOne) }
    Expect-Row $rows 'flow:interactions-idleTray' 'FAIL' '' 'interactions key=False: key FAIL'
    Assert-True 'interactions key=False: overall report has FAIL' (@($rows | Where-Object { $_.Status -eq 'FAIL' }).Count -ge 1)

    $rows = Invoke-ProbeScript $interactions 'probe-interactions.ps1'
    Expect-Row $rows 'flow:interactions-run' 'FAIL' '*log=False*' 'interactions no log: run FAIL'
    Expect-Row $rows 'flow:interactions-idleTray' 'FAIL' '' 'interactions no log: key FAIL'

    # --- probe-practice.ps1 (already fail-closed; verify) ---------------------
    $practiceKeys = @('start', 'busy', 'fit', 'wrong', 'arrow', 'empty', 'escape', 'number', 'click',
        'ime', 'clipboard', 'keyEscape', 'short', 'serviceEscape', 'disclose', 'reveal', 'return',
        'preselect', 'untouched', 'failed', 'retry', 'stale', 'save', 'free', 'active', 'collision',
        'narrow', 'completed', 'skip', 'replay', 'readOnly', 'sameFile', 'record', 'cancelKey', 'isolated')
    $practice = New-Sandbox 'probe-practice.ps1'
    $practiceGood = @($practiceKeys | ForEach-Object { "$_=True" }) + @('done')
    $rows = Invoke-ProbeScript $practice 'probe-practice.ps1' -Fixtures @{ 'practice.log' = (Fixture $practiceGood) }
    Expect-NoRow $rows 'flow:practice-run' 'practice good: no run FAIL row'
    Expect-Row $rows 'flow:practice-start' 'PASS' '' 'practice good: key PASS'
    Expect-RowCount $rows 35 'practice good: 35 checks'

    $rows = Invoke-ProbeScript $practice 'probe-practice.ps1' -Fixtures @{ 'practice.log' = (Fixture ($practiceGood + @('error=stage:Boom:Site'))) }
    Expect-Row $rows 'flow:practice-run' 'FAIL' '*incomplete*' 'practice error: run FAIL row added'
    Expect-Row $rows 'flow:practice-isolated' 'PASS' '' 'practice error: earlier PASS row retained by runner contract'

    # --- probe-library-layout.ps1 (already fail-closed; verify) --------------
    $layoutKeys = @('pages', 'groups', 'sticky', 'resize', 'selection', 'undo', 'ocr', 'clean', 'oneBatch', 'keepOrder', 'otherWriter', 'closed')
    $layout = New-Sandbox 'probe-library-layout.ps1'
    $layoutGood = @($layoutKeys | ForEach-Object { "$_=True" })
    $rows = Invoke-ProbeScript $layout 'probe-library-layout.ps1' -Fixtures @{ 'library-layout.log' = (Fixture $layoutGood) }
    Expect-Row $rows 'flow:library-layout-clean' 'PASS' '' 'library-layout good: clean PASS'
    Expect-RowCount $rows 12 'library-layout good: 12 checks'

    $layoutBad = @($layoutGood | ForEach-Object { if ($_ -eq 'clean=True') { 'clean=False' } else { $_ } }) + @('error=page:Boom:Site')
    $rows = Invoke-ProbeScript $layout 'probe-library-layout.ps1' -Fixtures @{ 'library-layout.log' = (Fixture $layoutBad) }
    Expect-Row $rows 'flow:library-layout-clean' 'FAIL' '' 'library-layout error: clean FAIL'
    Expect-Row $rows 'flow:library-layout-pages' 'PASS' '' 'library-layout error: earlier PASS row retained by runner contract'

    # --- probe-preview-workbench.ps1 -----------------------------------------
    $workbench = New-Sandbox 'probe-preview-workbench.ps1' -ExtraFiles @('probe-preview-workbench-local.ps1')
    $wbCommon = @(
        'w|step=draft|safe=True|actionsVisible=True',
        'w|step=A-text-text|pinChips=copy,save-as-new|editVisible=False|textBodyVisible=True|draftIsA=False|draftLen=0|chipsVisible=False|teachVisible=True|metaVisible=True|chips=copy,save-as-new',
        'w|step=B-chip-unpinned|clicked=False|fired=0|store=0',
        'w|step=C-accumulate|clicked=True|clicksFired=1|store=1|saved=True',
        'w|step=D-text-image-link|imgChips=copy-image|imgEditVisible=False|scaleAfterWheel=2.441406|linkChips=copy|crossClicked=False|fired=0',
        'w|step=burst|scale=2.44140625|n=1|resizeAvg=0.1',
        'w|step=E-image-image|originAfterPan=5.000;5.000|panChanged=True|scale=1.000000|origin=0.000;0.000',
        'w|step=F-forced|pinnedAfterRemove=False|glyph=empty|whenVisible=True|kindVisible=True|pinnedBefore=False|glyphBeforeClick=empty|pinnedAfterClick=True',
        'w|step=G-esc-dblclick|editStillVisible=False|square=True|size=112.0x112.0|scaleAfterDblClick=1.000000',
        'w|step=color-chips|chips=copy',
        'w|step=email-save|chips=copy,save-as-new|added=1',
        'w|step=files-chips|chips=open-path,locate-path,copy')
    $wbLocalOnly = @(
        'local|writes=0|pastes=0|pointer=False',
        'w|step=corner-start|contained=True|scaled=True|up=0.000|back=0.000',
        'w|step=corner-end|contained=True|scaled=True|up=0.000|back=0.000',
        'w|step=precision|fine=True|back=True|double=True|restored=True|n=1|resizeAvg=0.1',
        'w|step=minimum|floor=64.000|grow=156.250|shrinkDrift=0.000|growDrift=0.000',
        'w|step=dismissing|wheel=False|square=False|released=True',
        'w|step=H-local-move|xy0=100;100|xy1=160;140|xy2=160;140|pinned=True')
    $wbLocalGood = $wbLocalOnly + $wbCommon + @('done')
    $rows = Invoke-ProbeScript $workbench 'probe-preview-workbench.ps1' -Parameters @{ LocalInput = $true } -Fixtures @{ 'preview-workbench-local.log' = (Fixture $wbLocalGood) }
    Expect-RowCount $rows 31 'workbench local good: 31 checks'
    Assert-True 'workbench local good: no FAIL rows' (@($rows | Where-Object { $_.Status -ne 'PASS' }).Count -eq 0) "non-PASS: $(($rows | Where-Object { $_.Status -ne 'PASS' } | ForEach-Object { $_.Check + '=' + $_.Status + ' [' + $_.Detail + ']' }) -join ' ; ')"

    $rows = Invoke-ProbeScript $workbench 'probe-preview-workbench-local.ps1' -Fixtures @{ 'preview-workbench-local.log' = (Fixture $wbLocalGood) }
    Expect-RowCount $rows 31 'workbench local wrapper: 31 checks'
    Assert-True 'workbench local wrapper: no FAIL rows' (@($rows | Where-Object { $_.Status -ne 'PASS' }).Count -eq 0) 'wrapper reported non-PASS rows'

    $wbDesktopGood = @(
        'w|step=draft|safe=True|actionsVisible=True',
        'w|step=A-text-text|pinChips=copy,save-as-new|editVisible=False|textBodyVisible=True|draftIsA=False|draftLen=0|chipsVisible=False|teachVisible=True|metaVisible=True|chips=copy,save-as-new',
        'w|step=B-chip-unpinned|clicked=False|fired=0|store=0',
        'w|step=C-accumulate|clicked=True|clicksFired=1|store=1|saved=True',
        'w|step=D-text-image-link|imgChips=copy-image|imgEditVisible=False|scaleAfterWheel=2.441406|linkChips=copy|crossClicked=False|fired=0',
        'w|step=burst|scale=2.44140625|n=1|resizeAvg=0.1',
        'w|step=E-image-image|originAfterPan=5.000;5.000|panChanged=True|scale=1.000000|origin=0.000;0.000',
        'w|step=F-forced|pinnedAfterRemove=False|glyph=empty|whenVisible=True|kindVisible=True|pinnedBefore=False|glyphBeforeClick=empty|pinnedAfterClick=True',
        'w|step=G-esc-dblclick|editStillVisible=False|square=True|size=112.0x112.0|scaleAfterDblClick=1.000000',
        'w|step=H-window-drag|xy0=100;100|xy1=160;140|xy2=160;140|pinned=True|pressed=True|moved=True|start=100;100|move=160;140',
        'w|step=color-chips|chips=copy',
        'w|step=email-save|chips=copy,save-as-new|added=1',
        'w|step=files-chips|chips=open-path,locate-path,copy',
        'done')
    $rows = Invoke-ProbeScript $workbench 'probe-preview-workbench.ps1' -Fixtures @{ 'preview-workbench.log' = (Fixture $wbDesktopGood) }
    Expect-RowCount $rows 24 'workbench desktop good: 24 checks'
    Assert-True 'workbench desktop good: no FAIL rows' (@($rows | Where-Object { $_.Status -ne 'PASS' }).Count -eq 0) "non-PASS: $(($rows | Where-Object { $_.Status -ne 'PASS' } | ForEach-Object { $_.Check + '=' + $_.Status + ' [' + $_.Detail + ']' }) -join ' ; ')"
    Expect-Row $rows 'flow:preview-pin-drag' 'PASS' '' 'workbench desktop good: drag PASS'
    Expect-NoRow $rows 'flow:workbench-local' 'workbench desktop good: no local check'

    # Missing A-G steps: every defect check must FAIL (missing evidence), never PASS.
    $wbMissing = @(
        'local|writes=0|pastes=0|pointer=False',
        'w|step=draft|safe=True|actionsVisible=True',
        'w|step=burst|scale=2.44140625|n=1|resizeAvg=0.1',
        'w|step=color-chips|chips=copy',
        'w|step=email-save|chips=copy,save-as-new|added=1',
        'w|step=files-chips|chips=open-path,locate-path,copy',
        'w|step=H-local-move|xy0=100;100|xy1=160;140|xy2=160;140|pinned=True',
        'done')
    $rows = Invoke-ProbeScript $workbench 'probe-preview-workbench.ps1' -Parameters @{ LocalInput = $true } -Fixtures @{ 'preview-workbench-local.log' = (Fixture $wbMissing) }
    $defectNames = @(
        'defect:preview-stale-edit-overprint', 'defect:preview-draft-bleed', 'defect:preview-stale-chips-overprint',
        'defect:preview-chip-fires-unpinned', 'defect:preview-saveasnew-wrong-text', 'defect:preview-handler-accumulation',
        'defect:preview-chip-clicks-dead', 'defect:preview-chip-cross-kind', 'defect:preview-stale-zoom',
        'defect:preview-pin-glyph-stale', 'defect:preview-meta-missing', 'defect:preview-pin-click-inverted',
        'defect:preview-esc-no-exit', 'defect:preview-dblclick-no-reset')
    foreach ($defect in $defectNames) {
        Expect-Row $rows $defect 'FAIL' '*missing evidence*' "workbench missing steps: $defect FAIL (missing evidence)"
    }
    Expect-Row $rows 'flow:workbench-log-complete' 'FAIL' '' 'workbench missing steps: log-complete FAIL'
    $eight = @('defect:preview-stale-edit-overprint', 'defect:preview-draft-bleed', 'defect:preview-stale-chips-overprint',
        'defect:preview-chip-fires-unpinned', 'defect:preview-chip-cross-kind', 'defect:preview-pin-glyph-stale',
        'defect:preview-pin-click-inverted', 'defect:preview-esc-no-exit')
    foreach ($defect in $eight) {
        Expect-Row $rows $defect 'FAIL' '*missing evidence*' "workbench eight formerly-vacuous checks: $defect FAIL"
    }

    # Missing one field inside an existing step.
    $wbOneMissing = @($wbLocalGood | ForEach-Object { $_ -replace '\|draftIsA=False', '' })
    $rows = Invoke-ProbeScript $workbench 'probe-preview-workbench.ps1' -Parameters @{ LocalInput = $true } -Fixtures @{ 'preview-workbench-local.log' = (Fixture $wbOneMissing) }
    Expect-Row $rows 'defect:preview-draft-bleed' 'FAIL' '*missing evidence* A-text-text.draftIsA*' 'workbench missing field: draft-bleed FAIL'

    # Malformed boolean evidence fails closed.
    $wbMalformed = @($wbLocalGood | ForEach-Object { $_ -replace 'editVisible=False', 'editVisible=maybe' })
    $rows = Invoke-ProbeScript $workbench 'probe-preview-workbench.ps1' -Parameters @{ LocalInput = $true } -Fixtures @{ 'preview-workbench-local.log' = (Fixture $wbMalformed) }
    Expect-Row $rows 'defect:preview-stale-edit-overprint' 'FAIL' '*entry B*' 'workbench malformed boolean: edit-overprint FAIL'

    # Defect reproduces: FAIL (not PASS).
    $wbRepro = @($wbLocalGood | ForEach-Object { $_ -replace 'editVisible=False', 'editVisible=True' })
    $rows = Invoke-ProbeScript $workbench 'probe-preview-workbench.ps1' -Parameters @{ LocalInput = $true } -Fixtures @{ 'preview-workbench-local.log' = (Fixture $wbRepro) }
    Expect-Row $rows 'defect:preview-stale-edit-overprint' 'FAIL' '*entry B*' 'workbench reproduced defect: edit-overprint FAIL'

    # Desktop mode also fails closed on missing evidence.
    $wbDesktopMissing = @($wbDesktopGood | Where-Object { $_ -notmatch 'A-text-text|F-forced' })
    $rows = Invoke-ProbeScript $workbench 'probe-preview-workbench.ps1' -Fixtures @{ 'preview-workbench.log' = (Fixture $wbDesktopMissing) }
    Expect-Row $rows 'defect:preview-stale-edit-overprint' 'FAIL' '*missing evidence*' 'workbench desktop missing steps: edit-overprint FAIL'
    Expect-Row $rows 'defect:preview-pin-glyph-stale' 'FAIL' '*missing evidence*' 'workbench desktop missing steps: pin-glyph-stale FAIL'

    # --- probe-retention.ps1 -------------------------------------------------
    $retention = New-Sandbox 'probe-retention.ps1'
    $seedLog = (Fixture @('seed|e31=1|e31f=2|e31p=3', 'image|id=4|original=C:\temp\plain.png', 'imageFav|id=5|original=C:\temp\fav.png'))
    $goodCheck = 'check|oldPlainGone=True|oldFavKept=True|oldPinKept=True|freshKept=True|imageGone=False|imageOriginalCleared=True|imageFileGone=True|imageFavKept=True|imageFavFileKept=True|tlogRows=0'
    $rows = Invoke-ProbeScript $retention 'probe-retention.ps1' -Fixtures @{ 'retention-seed.log' = $seedLog; 'retention-check.log' = (Fixture @($goodCheck)) }
    Expect-RowCount $rows 4 'retention good: 4 checks'
    Assert-True 'retention good: no FAIL rows' (@($rows | Where-Object { $_.Status -ne 'PASS' }).Count -eq 0) "non-PASS: $(($rows | Where-Object { $_.Status -ne 'PASS' } | ForEach-Object { $_.Check + '=' + $_.Status + ' [' + $_.Detail + ']' }) -join ' ; ')"

    $rowGone = 'check|oldPlainGone=True|oldFavKept=True|oldPinKept=True|freshKept=True|imageGone=True|imageOriginalCleared=False|imageFileGone=True|imageFavKept=True|imageFavFileKept=True|tlogRows=0'
    $rows = Invoke-ProbeScript $retention 'probe-retention.ps1' -Fixtures @{ 'retention-seed.log' = $seedLog; 'retention-check.log' = (Fixture @($rowGone)) }
    Expect-Row $rows 'flow:retention-images' 'FAIL' '*row gone=True*' 'retention row deleted (old polluted signal): images FAIL'
    Expect-Row $rows 'flow:retention-history' 'PASS' '' 'retention row gone: other checks unaffected'

    $missingField = 'check|oldPlainGone=True|oldFavKept=True|oldPinKept=True|freshKept=True|imageGone=False|imageFileGone=True|imageFavKept=True|imageFavFileKept=True|tlogRows=0'
    $rows = Invoke-ProbeScript $retention 'probe-retention.ps1' -Fixtures @{ 'retention-seed.log' = $seedLog; 'retention-check.log' = (Fixture @($missingField)) }
    Expect-Row $rows 'flow:retention-images' 'FAIL' '*cleared=*' 'retention missing imageOriginalCleared: images FAIL'

    $badTranslation = 'check|oldPlainGone=True|oldFavKept=True|oldPinKept=True|freshKept=True|imageGone=False|imageOriginalCleared=True|imageFileGone=True|imageFavKept=True|imageFavFileKept=True|tlogRows=2'
    $rows = Invoke-ProbeScript $retention 'probe-retention.ps1' -Fixtures @{ 'retention-seed.log' = $seedLog; 'retention-check.log' = (Fixture @($badTranslation)) }
    Expect-Row $rows 'flow:retention-translation' 'FAIL' '*rows=2*' 'retention unswept translation: FAIL'

    $rows = Invoke-ProbeScript $retention 'probe-retention.ps1' -Fixtures @{ 'retention-seed.log' = $seedLog }
    Expect-Row $rows 'flow:retention-images' 'FAIL' '*no check log*' 'retention no check log: images FAIL'
    Expect-RowCount $rows 4 'retention no check log: 4 FAIL rows'
    Assert-True 'retention no check log: all FAIL' (@($rows | Where-Object { $_.Status -ne 'FAIL' }).Count -eq 0) 'expected only FAIL rows'
} finally {
    $env:TEMP = $oldTemp
    Remove-Item Env:SHIYU_SIGNAL_FIXTURE_DIR -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}

Write-Host ("TOTAL: PASS {0} / FAIL {1}" -f $script:PassCount, $script:FailCount)
if ($script:FailCount -gt 0) { exit 1 }
exit 0
