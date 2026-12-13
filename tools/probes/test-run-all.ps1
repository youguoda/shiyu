# Exercise the real runner and powershell.exe exit codes, never the app.
# Only run-all.ps1 is copied. The library and every probe in TEMP are stubs.
# ASCII only (see lib.ps1 header).

$ErrorActionPreference = 'Stop'
$powershell = Join-Path $PSHOME 'powershell.exe'
$oldTemp = $env:TEMP
$root = Join-Path $oldTemp ('shiyu-runner-test-' + [guid]::NewGuid().ToString('N'))
$runner = Join-Path $root 'run-all.ps1'
$report = Join-Path $root 'shiyu-probe-results\results.txt'

function Set-FakeProbe([string]$Name, [string]$Body) {
    Set-Content -LiteralPath (Join-Path $root "probe-$Name.ps1") -Encoding ASCII `
        -Value @('param([string]$Exe)', $Body)
}

function Test-Run {
    param([string]$Case, [int]$Code, [string[]]$Options, [string[]]$Expect, [string[]]$Absent)

    if (Test-Path -LiteralPath $report) { Remove-Item -LiteralPath $report }
    $output = & $powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $runner -SkipCoexistence @Options
    $actual = $LASTEXITCODE
    $text = $output -join "`n"
    if ($actual -ne $Code) { throw "${Case}: exit $actual, expected $Code`n$text" }
    if (-not (Test-Path -LiteralPath $report -PathType Leaf)) { throw "${Case}: no report`n$text" }
    $saved = Get-Content -LiteralPath $report -Raw -Encoding UTF8
    foreach ($part in @('TOTAL:', 'coexistence: EXCLUDED (-SkipCoexistence)') + $Expect) {
        if (-not $saved.Contains($part) -or -not $text.Contains($part)) {
            throw "${Case}: missing '$part' in report or stdout`n$saved`n$text"
        }
    }
    foreach ($part in $Absent) {
        if ($saved.Contains($part) -or $text.Contains($part)) { throw "${Case}: unexpected '$part'`n$text" }
    }
    Write-Host "PASS $Case (exit $actual)"
}

New-Item -ItemType Directory -Path $root | Out-Null
try {
    # Process-local only. Do not read, replace or remove a real run's report.
    $env:TEMP = $root
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'run-all.ps1') -Destination $runner
    $lib = Join-Path $root 'lib.ps1'
    @'
$ErrorActionPreference = 'Stop'
$script:ProbeResultRoot = Join-Path $env:TEMP 'shiyu-probe-results'
New-Item -ItemType Directory -Force -Path $script:ProbeResultRoot | Out-Null
function Get-DefaultProbeExe { Join-Path $PSScriptRoot 'lib.ps1' }
'@ | Set-Content -LiteralPath $lib -Encoding ASCII

    # Use filenames only. Even excluded, manual probes have harmless doubles.
    foreach ($file in Get-ChildItem -LiteralPath $PSScriptRoot -Filter 'probe-*.ps1' -File) {
        Set-FakeProbe $file.BaseName.Substring(6) @'
$name = [IO.Path]::GetFileNameWithoutExtension($PSCommandPath).Substring(6)
[pscustomobject]@{ Check="fake:$name"; Status='PASS'; Detail='ok' }
'@
    }
    Set-FakeProbe 'result-editor' "[pscustomobject]@{ Check='defect:known-red'; Status='FAIL'; Detail='regression' }"
    Test-Run 'default includes result-editor and gates defects' 1 `
        -Expect 'defect:known-red', 'FAIL 1 / SKIP 0', 'fake:preview-churn', 'fake:shortcuts' `
        -Absent 'fake:free-engines', 'fake:capture-restore', 'fake:reverse ', 'fake:image-paste', 'fake:batch-paste'

    Test-Run 'nightly local windows' 0 -Options '-Strict', '-Name', 'shortcuts,expressions,update-flow,preview-workbench-local' `
        -Expect 'PASS 4 / FAIL 0 / SKIP 0', 'fake:shortcuts', 'fake:expressions', 'fake:update-flow', 'fake:preview-workbench-local' `
        -Absent 'fake:panel', 'defect:known-red', 'fake:preview-workbench '

    Set-FakeProbe 'result-editor' @'
[pscustomobject]@{ Check='flow:editor'; Status='PASS'; Detail=(('x' * 250) + 'end-of-detail' + [char]0x4e2d) }
'@
    Test-Run 'strict subset, no duplicates' 0 -Options '-Strict', '-Name', 'result-editor,bar,bar' `
        -Expect 'PASS 2 / FAIL 0 / SKIP 0', 'probes: bar,result-editor', 'flow:editor', 'end-of-detail', 'fake:bar' `
        -Absent 'fake:panel'
    if (-not (Get-Content -LiteralPath $report -Raw -Encoding UTF8).Contains([char]0x4e2d)) {
        throw 'report lost non-ASCII detail'
    }

    Set-FakeProbe 'panel' "[pscustomobject]@{ Check='flow:skip'; Status='SKIP'; Detail='user present' }"
    Test-Run 'skip only' 0 -Options '-Name', 'panel' -Expect 'PASS 0 / FAIL 0 / SKIP 1', 'user present'
    Test-Run 'strict skip' 2 -Options '-Name', 'panel,bar', '-Strict' -Expect 'PASS 1 / FAIL 0 / SKIP 1', 'user present'
    Set-FakeProbe 'bar' "[pscustomobject]@{ Check='window:red'; Status='FAIL'; Detail='missing' }"
    Test-Run 'fail outranks strict skip' 1 -Options '-Name', 'bar,panel', '-Strict' `
        -Expect 'PASS 0 / FAIL 1 / SKIP 1', 'window:red', 'flow:skip'

    Remove-Item -LiteralPath (Join-Path $root 'probe-bar.ps1')
    Set-FakeProbe 'bar-newest' @'
[pscustomobject]@{ Check='flow:before-throw'; Status='PASS'; Detail='kept' }
throw 'synthetic exception'
'@
    Set-FakeProbe 'bar-sharp' 'return'
    Test-Run 'missing, throw and empty still report and continue' 1 `
        -Options '-Name', 'bar,bar-newest,bar-sharp,result-editor' `
        -Expect 'PASS 2 / FAIL 3 / SKIP 0', 'probe-bar.ps1', 'flow:before-throw', 'synthetic exception', `
            'probe-bar-sharp', 'no checks', 'flow:editor'

    Set-FakeProbe 'settings' @'
'stray output'
[pscustomobject]@{ Check='bad:status'; Status='UNKNOWN'; Detail='invalid status' }
[pscustomobject]@{ Check=' '; Status='PASS'; Detail='blank name' }
[pscustomobject]@{ Check='bad:detail'; Status='PASS' }
[pscustomobject]@{ Check='bad:array'; Status=@('PASS','FAIL'); Detail='not a string' }
[pscustomobject]@{ Check='flow:after-bad'; Status='PASS'; Detail='kept' }
'@
    Test-Run 'reject each malformed row' 1 -Options '-Name', 'settings' `
        -Expect 'PASS 1 / FAIL 5 / SKIP 0', 'invalid check', 'flow:after-bad'

    Set-FakeProbe 'library' @'
[pscustomobject]@{ Check='flow:before-exit'; Status='PASS'; Detail='kept' }
exit 7
'@
    Test-Run 'nonzero child exit after a valid row' 1 -Options '-Name', 'library' `
        -Expect 'PASS 1 / FAIL 1 / SKIP 0', 'flow:before-exit', 'runner:probe-library'

    foreach ($bad in 'panel,reverse', 'panel,*', '..\bar', 'panel,') {
        Test-Run "reject $bad before running anything" 1 -Options '-Name', $bad `
            -Expect 'PASS 0 / FAIL 1 / SKIP 0', 'invalid probe name' -Absent '== probe-', 'fake:', 'flow:skip'
    }
    Test-Run 'missing executable' 1 -Options '-Exe', (Join-Path $root 'missing.exe') `
        -Expect 'PASS 0 / FAIL 1 / SKIP 0', 'probe exe not found' -Absent '== probe-'
    Set-Content -LiteralPath $lib -Encoding ASCII -Value "throw 'synthetic setup exception'"
    Test-Run 'library setup failure' 1 -Options '-Name', 'panel' `
        -Expect 'PASS 0 / FAIL 1 / SKIP 0', 'synthetic setup exception' -Absent '== probe-'
} finally {
    $env:TEMP = $oldTemp
    Remove-Item -LiteralPath $root -Recurse -Force
}
