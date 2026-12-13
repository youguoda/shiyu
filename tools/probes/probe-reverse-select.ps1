# probe-reverse-select.ps1 - the reverse input box's finished output can be selected
# with the mouse and copied (user request 2026-10-05).
#
# The DEBUG command "reverse-select" (with SHIYU_FAKE_BACKEND=1: a deterministic
# "[EN] " + input, no network) puts a sentence into the box, waits for the result,
# and checks the selectable Markdown document and its configured line height.
# It then selects the first characters and asks whether Copy can
# execute - asked, never executed, so the user's clipboard is never touched.
# reverse-select.png lands in the data dir for a human look.
#
# Checks:
#   - flow:reverse-select-isolated        no activation, target, clipboard write or paste
#   - flow:reverse-output-selectable      the settled output is the read-only box; the label is gone
#   - flow:reverse-output-copyable        the selection holds the expected text and Copy can execute
#   - flow:reverse-output-same-line-pitch the box uses the compact content line height
#   - flow:reverse-composition            committing composition without a second edit arms translation
#
# ASCII only (see lib.ps1 header).

param([string]$Exe = '')

. (Join-Path $PSScriptRoot 'lib.ps1')

if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks

$dataDir = Join-Path $env:TEMP ('shiyu-probe-run\reverse-select-' + [guid]::NewGuid().ToString('N'))
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dataDir 'reverse-select.log'

$p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd 'reverse-select' -ExtraEnv @{
    SHIYU_PROBE_CLIPBOARD = '0'
    SHIYU_FAKE_BACKEND = '1'
}
try {
    $deadline = (Get-Date).AddSeconds(40)
    while (-not (Test-Path $log) -and (Get-Date) -lt $deadline) { if ($p.WaitForExit(150)) { break } }
} finally {
    if ($p) { Stop-ProbeApp $p }
}

if (-not (Test-Path $log)) {
    Add-Check 'flow:reverse-output-selectable' 'FAIL' 'the command wrote no log within 40s'
    Add-Check 'flow:reverse-output-copyable' 'SKIP' 'nothing to select'
    return $script:Checks
}

$settled = $null
$selected = $null
$pitch = $null
$lines = @(Get-Content $log -Encoding UTF8)
$isolated = $lines[-1] -ceq 'done' -and @($lines -cmatch '^isolated\|').Count -eq 1 -and
    $lines -ccontains 'isolated|active=False|target=False|writes=0|pastes=0|visible=True' -and !($lines -match '^error=')
Add-Check 'flow:reverse-select-isolated' $(if ($isolated) { 'PASS' } else { 'FAIL' }) `
    "$(@($lines -match '^(isolated\||error=)') -join ', ') log=$log"
foreach ($line in $lines) {
    if ($line -match '^settled\|box=(\w+)\|readOnly=(\w+)\|label=(\w+)\|text=(.*)$') {
        $settled = @{ Box = $Matches[1]; ReadOnly = $Matches[2]; Label = $Matches[3]; Text = $Matches[4] }
    } elseif ($line -match '^pitch\|box=([^|]+)\|label=([^|]+)\|lines=(\d+)$') {
        $pitch = @{ Box = $Matches[1]; Label = $Matches[2]; Lines = [int]$Matches[3] }
    } elseif ($line -match '^selected\|text=(.*)\|canCopy=(\w+)$') {
        $selected = @{ Text = $Matches[1]; CanCopy = $Matches[2] }
    }
}

$states = ($lines | Where-Object { $_ -like 'state|*' }) -join ' '
$ok = $lines -contains 'composition|held=True|finished=True'
$detail = if ($ok) { 'held during composition and translated after commit' } else { "composition failed: $states" }
Add-Check 'flow:reverse-composition' $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

$expected = '[EN] hello probe, this sentence runs long enough to wrap onto a second line of the reverse box'
$ok = $settled -and $settled.Box -eq 'True' -and $settled.ReadOnly -eq 'True' -and $settled.Label -eq 'False' -and $settled.Text -eq $expected
$detail = if ($settled) { "box {0}, read-only {1}, label {2}, text '{3}'" -f $settled.Box, $settled.ReadOnly, $settled.Label, $settled.Text } else { 'no settled line' }
Add-Check 'flow:reverse-output-selectable' $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

$copyable = $selected -and $selected.Text -eq '[EN]' -and $selected.CanCopy -eq 'True'
$detail = if ($selected) { "selected '{0}', copy can execute: {1}" -f $selected.Text, $selected.CanCopy } else { 'no selection line' }
Add-Check 'flow:reverse-output-copyable' $(if ($copyable) { 'PASS' } else { 'FAIL' }) $detail

# The layout of the same Markdown document must still match the line-height token.
if (-not $pitch -or $pitch.Lines -lt 2) {
    Add-Check 'flow:reverse-output-same-line-pitch' 'FAIL' 'the output never wrapped onto a second line'
} else {
    $inv = [Globalization.CultureInfo]::InvariantCulture
    $gap = [Math]::Abs([double]::Parse($pitch.Box, $inv) - [double]::Parse($pitch.Label, $inv))
    Add-Check 'flow:reverse-output-same-line-pitch' $(if ($gap -le 0.5) { 'PASS' } else { 'FAIL' }) `
        ("{0} lines; selectable box pitch {1} DIP, expected {2} DIP" -f $pitch.Lines, $pitch.Box, $pitch.Label)
}

return $script:Checks
