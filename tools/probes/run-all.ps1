# run-all.ps1 - run every Shiyu visual probe in sequence (ticket 15).
#
# One command, repeatable. Prints a PASS/FAIL/SKIP(reason) table to stdout
# and writes it, with every screenshot, to %TEMP%\shiyu-probe-results
# (never into the repository).
#
# Exit 1 for any FAIL (including defect:* or a broken probe), 2 for SKIP
# under -Strict with no FAIL, otherwise 0. Always report before exiting.
#
# ASCII only (see lib.ps1 header).

[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Position = 0)][string]$Exe = '',
    [switch]$SkipCoexistence,
    [switch]$Strict,
    [Alias('Names')][string[]]$Name
)

$ErrorActionPreference = 'Stop'
$script:ProbeResultRoot = Join-Path $env:TEMP 'shiyu-probe-results'
$all = New-Object System.Collections.ArrayList
$started = Get-Date

# The only source of script names, including for subsets. Never discover
# probe-*.ps1: some manual probes use real input, the clipboard or the network.
$probeNames = @(
    'bar', 'bar-newest', 'bar-sharp', 'panel', 'settings', 'library', 'quickbar', 'preview',
    'tray', 'shortcuts', 'caret', 'tooltip', 'reverse-select', 'reverse-enter', 'settings-front', 'source-icons',
    'content-size', 'ui-layout', 'monitors', 'accessibility', 'panel-templates', 'translation-log', 'result-editor', 'editor-flow', 'interactions', 'paste-delivery', 'library-ai', 'library-layout', 'preview-image',
    'credentials', 'model-speed', 'expressions', 'practice', 'recording', 'location', 'badge', 'bar-pin', 'scroll-lane', 'markdown', 'stream-jank', 'auto-backup',
    'panel-dictionary', 'settings-more', 'panel-speech', 'ocr', 'ocr-library', 'vocabulary', 'degraded-shell',
    'overlay-pin', 'preview-pin', 'folder-open-locate', 'bar-dock', 'retention', 'backup-nonempty', 'update-flow',
    'settings-cycle', 'bar-dock-start', 'bar-slide', 'bar-keys', 'bar-keys2', 'preview-workbench-local', 'preview-workbench',
    'preview-multipin', 'window-resize', 'preview-anchor', 'preview-zoom-perf',
    'preview-decode-cost', 'preview-churn', 'preview-detail'
)

function Add-RunnerFailure([string]$Source, [string]$Detail) {
    $null = $all.Add([pscustomobject]@{
        Check = "runner:$Source"; Status = 'FAIL'; Detail = $Detail })
    Write-Host "  [FAIL] runner:$Source - $Detail"
}

# --- coexistence with the user's real instance -------------------------------

function Invoke-CoexistenceChecks {
    Write-Host '== coexistence checks =='

    # 1. A probe must run while the REAL single-instance mutex is held by
    #    someone else - that is what "running beside the user's instance"
    #    means. The caller holds Local\Shiyu for the duration.
    $dataDir = Join-Path $env:TEMP 'shiyu-probe-run\coexist'
    & (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir | Out-Null
    $probe = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd ''
    try {
        Start-Sleep -Seconds 5
        $alive = -not $probe.HasExited
    } finally {
        Stop-ProbeApp $probe
    }
    $null = $all.Add([pscustomobject]@{
        Check = 'coexistence:probe-beside-user-mutex'
        Status = $(if ($alive) { 'PASS' } else { 'FAIL' })
        Detail = 'probe stayed alive while Local\Shiyu was held elsewhere (per-directory mutex)' })
    Write-Host ("  [{0}] coexistence:probe-beside-user-mutex" -f $all[-1].Status)

    # 2. Two probes on the SAME directory must still reject each other.
    #    A second probe broadcasts "another instance" on its way out, which
    #    would pop the library window of any REAL running instance - so this
    #    check is skipped whenever a Shiyu process from outside this
    #    worktree is running.
    $userRunning = @(Get-Process -Name 'Shiyu.App' -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path -notlike '*guodapro-wt*' })
    if ($userRunning.Count -gt 0) {
        $null = $all.Add([pscustomobject]@{
            Check = 'coexistence:probe-mutex-per-dir'
            Status = 'SKIP'
            Detail = 'a real Shiyu instance is running; the same-dir rejection test broadcasts an activation message' })
    } else {
        $a = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd ''
        $b = $null
        try {
            Start-Sleep -Seconds 3
            $b = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd ''
            $secondRejected = $b.WaitForExit(15000)
        } finally {
            if ($b) { Stop-ProbeApp $b }
            Stop-ProbeApp $a
        }
        $null = $all.Add([pscustomobject]@{
            Check = 'coexistence:probe-mutex-per-dir'
            Status = $(if ($secondRejected) { 'PASS' } else { 'FAIL' })
            Detail = 'second probe on the same data directory exited (mutex is per-directory)' })
    }
    Write-Host ("  [{0}] coexistence:probe-mutex-per-dir" -f $all[-1].Status)
}

# --- window probes ------------------------------------------------------------

function Invoke-WindowProbe([string]$ProbeName) {
    $source = "probe-$ProbeName"
    Write-Host "== $source =="
    $path = Join-Path $PSScriptRoot "$source.ps1"
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "missing script: $source.ps1" }

    # Consume the success stream as it arrives. Assignment would lose every
    # preceding row if a probe threw after emitting some checks.
    $row = 0
    & $path -Exe $Exe | ForEach-Object {
        $row++
        if ($_.Check -isnot [string] -or [string]::IsNullOrWhiteSpace($_.Check) -or
            $_.Status -isnot [string] -or $_.Status -cnotin @('PASS', 'FAIL', 'SKIP') -or
            $_.Detail -isnot [string] -or [string]::IsNullOrWhiteSpace($_.Detail)) {
            Add-RunnerFailure $source "invalid check #$row (expected Check, PASS/FAIL/SKIP and Detail): $_"
        } else {
            $null = $all.Add([pscustomobject]@{
                Check = $_.Check; Status = $_.Status; Detail = $_.Detail })
        }
    }
    if (-not $?) { throw 'probe command failed' }
    if ($row -eq 0) { throw 'probe returned no checks' }
}

$selected = @()
try {
    if ($PSBoundParameters.ContainsKey('Name')) {
        # powershell.exe -File on PS 5.1 passes comma-separated names as one string.
        $requested = @(($Name -join ',') -split ',' | ForEach-Object { $_.Trim() })
        foreach ($item in $requested) {
            if ($item -notin $probeNames) { throw "invalid probe name: '$item'" }
        }
        $selected = @($probeNames | Where-Object { $_ -in $requested })
    } else {
        $selected = $probeNames
    }
    if ($selected.Count -eq 0) { throw 'invalid probe name: empty selection' }

    . (Join-Path $PSScriptRoot 'lib.ps1')
    if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
    if (-not (Test-Path -LiteralPath $Exe -PathType Leaf)) {
        throw "probe exe not found: $Exe (build src\Shiyu.App -c Debug first)"
    }

    if (-not $SkipCoexistence) {
        $realMutex = $null
        try {
            $realMutex = New-Object System.Threading.Mutex($false, 'Local\Shiyu')
            Invoke-CoexistenceChecks
        } catch {
            Add-RunnerFailure 'coexistence' $_.Exception.Message
        } finally {
            if ($realMutex) { $realMutex.Dispose() }
        }
    }
    foreach ($probeName in $selected) {
        try { Invoke-WindowProbe $probeName }
        catch { Add-RunnerFailure "probe-$probeName" $_.Exception.Message }
    }
} catch {
    Add-RunnerFailure 'setup' $_.Exception.Message
}

# --- report -------------------------------------------------------------------

$elapsed = [int]((Get-Date) - $started).TotalSeconds
$pass = @($all | Where-Object Status -eq 'PASS').Count
$fail = @($all | Where-Object Status -eq 'FAIL').Count
$skip = @($all | Where-Object Status -eq 'SKIP').Count

# Use the same untruncated text for stdout and the file. Print first so a
# write error cannot hide the checks, and never return success in that case.
$report = @(
    "shiyu probe run $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
    "exe: $Exe"
    "probes: $($selected -join ',')"
    "strict: $Strict"
    if ($SkipCoexistence) { 'coexistence: EXCLUDED (-SkipCoexistence)' } else { 'coexistence: enabled' }
    ''
    '{0,-44} {1,-6} {2}' -f 'Check', 'Status', 'Detail'
    foreach ($c in $all) { '{0,-44} {1,-6} {2}' -f $c.Check, $c.Status, $c.Detail }
    ''
    "TOTAL: PASS $pass / FAIL $fail / SKIP $skip ($($all.Count) checks, ${elapsed}s)"
)
$report
New-Item -ItemType Directory -Force -Path $script:ProbeResultRoot | Out-Null
$report | Set-Content -LiteralPath (Join-Path $script:ProbeResultRoot 'results.txt') -Encoding UTF8
"results and screenshots: $($script:ProbeResultRoot)"

if ($fail -gt 0) { exit 1 }
if ($Strict -and $skip -gt 0) { exit 2 }
exit 0
