# probe-preview-workbench.ps1 - the pinned preview workbench's cross-show stale
# state matrix (user report 2026-10-20: doubled text, leftover chips over the
# teach row, draft bleed into other entries, image zoom/pan carried across).
#
# The DEBUG command "preview-workbench" drives the whole matrix in the probe
# instance: pin A, set a draft, unpin, preview B, click the leftover chips
# (save-as-new only - it writes the probe store, never the clipboard), three
# pin/unpin cycles then one more click, text -> image -> link, image pan then
# switch images, delete the pinned card, Esc in the edit box, double-click on
# a zoomed image. Log: w|step=<name>|field=value..., last line done.
#
# -LocalInput checks in-window coordinates, pan and a programmatic window
# move. Only the default desktop path can verify pointer drag and capture.
# Checks: flow:* must be green; defect:* FAIL = the defect reproduces (the
# known stale-state family this probe was built to pin down).
#
# ASCII only (see lib.ps1 header).

param([string]$Exe = '', [switch]$LocalInput)

. (Join-Path $PSScriptRoot 'lib.ps1')

if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks

if (-not $LocalInput -and (Test-UserPresent)) {
    Add-Check 'flow:preview-workbench' 'SKIP' 'user present - window drag probe stood down'
    return $script:Checks
}

$command = if ($LocalInput) { 'preview-workbench-local' } else { 'preview-workbench' }
$dataDir = Join-Path $env:TEMP ("shiyu-probe-run\$command-" + [guid]::NewGuid().ToString('N'))
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dataDir "$command.log"

$p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd $command -ExtraEnv @{
    SHIYU_FAKE_BACKEND = '1'
    SHIYU_PROBE_CLIPBOARD = '0'
}
try {
    $deadline = (Get-Date).AddSeconds(90)
    while (-not (Test-Path $log) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
    while ((Get-Date) -lt $deadline -and (Test-Path $log) -and (@(Select-String -Path $log -Pattern '^done').Count -eq 0)) {
        Start-Sleep -Milliseconds 500
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}

if (-not (Test-Path $log)) {
    Add-Check 'flow:workbench-log-complete' 'FAIL' 'the command wrote no log within 90s'
    return $script:Checks
}

$steps = @{}
$raw = @(Get-Content $log -Encoding UTF8)
$done = $raw[-1] -ceq 'done' -and @($raw -ceq 'done').Count -eq 1
$errored = $false
foreach ($line in $raw) {
    if ($line -match '^error\|') { $errored = $true }
    if ($line -match '^w\|step=([\w-]+)\|(.*)$') {
        if ($steps.ContainsKey($Matches[1])) { $errored = $true }
        $fields = @{}
        foreach ($pair in $Matches[2].Split('|')) {
            $kv = $pair.Split('=', 2)
            if ($kv.Count -eq 2) { $fields[$kv[0]] = $kv[1] }
        }
        $steps[$Matches[1]] = $fields
    }
}

# A missing step returns $null (never an empty table), so absence is explicit.
function Get-Step([string]$Name) {
    if ($steps.ContainsKey($Name)) { return $steps[$Name] }
    return $null
}

function Field($Step, [string]$Key, [string]$Fallback) {
    if ($null -ne $Step -and $Step.ContainsKey($Key)) { return [string]$Step[$Key] }
    return $Fallback
}

function ConvertTo-InvariantDouble([string]$Text) {
    $value = 0.0
    if ([double]::TryParse($Text, [System.Globalization.NumberStyles]::Float,
        [System.Globalization.CultureInfo]::InvariantCulture, [ref]$value)) { return $value }
    return -1.0
}

# Strict boolean for evidence fields: only the exact log tokens True/False are
# valid; anything else yields $null and its check fails closed.
function ConvertTo-ProbeBool($Step, [string]$Key) {
    $text = Field $Step $Key ''
    if ($text -ceq 'True') { return $true }
    if ($text -ceq 'False') { return $false }
    return $null
}

# Evidence gate for negative assertions: every listed Step.field must exist
# and parse as expected. Missing evidence is an explicit FAIL, never a vacuous
# PASS (audit probes02-F003).
function Add-EvidenceCheck([string]$Name, [string[]]$Required, [scriptblock]$Test) {
    $missing = @()
    foreach ($item in $Required) {
        $split = $item.Split('.', 2)
        $stepName = $split[0]
        $key = $split[1]
        if (-not $steps.ContainsKey($stepName)) {
            $label = "step:$stepName"
            if ($missing -notcontains $label) { $missing += $label }
            continue
        }
        if (-not $steps[$stepName].ContainsKey($key)) {
            $missing += "$stepName.$key"
        }
    }
    if ($missing.Count -gt 0) {
        Add-Check $Name 'FAIL' ("missing evidence, cannot judge: " + ($missing -join ', '))
        return
    }
    $verdict = & $Test
    $detail = if ($verdict -and $verdict.Detail) { [string]$verdict.Detail } else { 'check produced no detail' }
    $ok = [bool]($verdict -and $verdict.Ok)
    Add-Check $Name $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail
}

$a = Get-Step 'A-text-text'
$b = Get-Step 'B-chip-unpinned'
$c = Get-Step 'C-accumulate'
$d = Get-Step 'D-text-image-link'
$e = Get-Step 'E-image-image'
$f = Get-Step 'F-forced'
$g = Get-Step 'G-esc-dblclick'

# --- flow: the parts that already work ----------------------------------------

if ($LocalInput) {
    $ok = $done -and !$errored -and @($raw -cmatch '^local\|').Count -eq 1 -and
        $raw -ccontains 'local|writes=0|pastes=0|pointer=False' -and $steps.ContainsKey('H-local-move') -and
        !$steps.ContainsKey('H-window-drag')
    Add-Check 'flow:workbench-local' $(if ($ok) { 'PASS' } else { 'FAIL' }) "memory clipboard and local coordinates; log=$log"
    $ok = (Field $e 'panChanged' '?') -ceq 'True'
    Add-Check 'flow:workbench-local-pan' $(if ($ok) { 'PASS' } else { 'FAIL' }) 'panned before switching pictures'
    $fine = Get-Step 'precision'
    $ok = $fine.fine -ceq 'True' -and $fine.back -ceq 'True' -and $fine.double -ceq 'True' -and
        $fine.restored -ceq 'True' -and $fine.n -ceq '1'
    Add-Check 'flow:workbench-precision-wheel' $(if ($ok) { 'PASS' } else { 'FAIL' }) `
        "8x15=$($fine.fine) layouts=$($fine.n) -120=$($fine.back) +240=$($fine.double) 4x-60=$($fine.restored)"
    $minimum = Get-Step 'minimum'
    $floor = ConvertTo-InvariantDouble (Field $minimum 'floor' '')
    $grow = ConvertTo-InvariantDouble (Field $minimum 'grow' '')
    $shrinkDrift = ConvertTo-InvariantDouble (Field $minimum 'shrinkDrift' '')
    $growDrift = ConvertTo-InvariantDouble (Field $minimum 'growDrift' '')
    $ok = [Math]::Abs($floor - 64) -le 2 -and [Math]::Abs($grow - 156.25) -le 2 -and
        $shrinkDrift -ge 0 -and $shrinkDrift -le 2 -and $growDrift -ge 0 -and $growDrift -le 2
    Add-Check 'flow:workbench-minimum-anchor' $(if ($ok) { 'PASS' } else { 'FAIL' }) `
        "image width $floor to $grow DIP; center drift down=$shrinkDrift up=$growDrift DIP"
    foreach ($corner in 'start','end') {
        $step = Get-Step "corner-$corner"
        $up = ConvertTo-InvariantDouble (Field $step 'up' '')
        $back = ConvertTo-InvariantDouble (Field $step 'back' '')
        $ok = $step.contained -ceq 'True' -and $step.scaled -ceq 'True' -and
            $up -ge 0 -and $up -le 2 -and $back -ge 0 -and $back -le 2
        Add-Check "flow:workbench-corner-$corner" $(if ($ok) { 'PASS' } else { 'FAIL' }) `
            "inside=$($step.contained) pixels=$($step.scaled) anchor up=$up back=$back DIP"
    }
    $closing = Get-Step 'dismissing'
    $ok = $closing.wheel -ceq 'False' -and $closing.square -ceq 'False' -and $closing.released -ceq 'True'
    Add-Check 'flow:workbench-dismissing-input' $(if ($ok) { 'PASS' } else { 'FAIL' }) `
        "late wheel=$($closing.wheel) square=$($closing.square) released=$($closing.released)"
}

$draft = Get-Step 'draft'
$ok = (Field $draft 'safe' '?') -eq 'True' -and (Field $draft 'actionsVisible' '?') -eq 'True'
Add-Check 'flow:workbench-draft-resume' $(if ($ok) { 'PASS' } else { 'FAIL' }) 'Esc keeps draft, continue editing restores it, unpin asks before discarding, actions visible'

$pinChips = Field $a 'pinChips' 'missing'
$ok = $pinChips -eq 'copy,save-as-new'
Add-Check 'flow:workbench-chip-table-text' $(if ($ok) { 'PASS' } else { 'FAIL' }) "pinned text card chips: $pinChips"

$imgChips = Field $d 'imgChips' 'missing'
$ok = $imgChips -eq 'copy-image'
Add-Check 'flow:workbench-chip-table-image' $(if ($ok) { 'PASS' } else { 'FAIL' }) "pinned image card chips: $imgChips"

$colorChips = Field (Get-Step 'color-chips') 'chips' 'missing'
$ok = $colorChips -eq 'copy'
Add-Check 'flow:workbench-chip-table-color' $(if ($ok) { 'PASS' } else { 'FAIL' }) "pinned color card chips: $colorChips"

$emailChips = Field (Get-Step 'email-save') 'chips' 'missing'
$emailAdded = Field (Get-Step 'email-save') 'added' '-1'
$ok = $emailChips -like '*save-as-new*' -and ([int]$emailAdded -ge 1)
Add-Check 'flow:workbench-email-save' $(if ($ok) { 'PASS' } else { 'FAIL' }) "email save-as-new landed in the store: chips=$emailChips, added=$emailAdded"

$filesChips = Field (Get-Step 'files-chips') 'chips' 'missing'
$ok = $filesChips -eq 'open-path,locate-path,copy'
Add-Check 'flow:workbench-chip-table-files' $(if ($ok) { 'PASS' } else { 'FAIL' }) "pinned files card chips: $filesChips"

$ok = $done -and (-not $errored) -and $a.Count -and $b.Count -and $c.Count -and $d.Count -and $e.Count -and $f.Count -and $g.Count
Add-Check 'flow:workbench-log-complete' $(if ($ok) { 'PASS' } else { 'FAIL' }) "done=$done errorLine=$errored steps=$($steps.Count)"

# --- defect repros (FAIL = the defect reproduces) ------------------------------

# Each check names the Step.field evidence it needs. Missing evidence is FAIL;
# a negative assertion is never satisfied by an absent or malformed field.

Add-EvidenceCheck 'defect:preview-stale-edit-overprint' @('A-text-text.editVisible', 'A-text-text.textBodyVisible') {
    $editVisible = ConvertTo-ProbeBool $a 'editVisible'
    $textBodyVisible = ConvertTo-ProbeBool $a 'textBodyVisible'
    $ok = ($null -ne $editVisible) -and ($null -ne $textBodyVisible) -and -not ($editVisible -and $textBodyVisible)
    [pscustomobject]@{ Ok = $ok; Detail = "entry B: readonly body + edit box both visible: $textBodyVisible/$editVisible" }
}

Add-EvidenceCheck 'defect:preview-draft-bleed' @('A-text-text.draftIsA', 'A-text-text.draftLen') {
    $draftIsA = ConvertTo-ProbeBool $a 'draftIsA'
    $ok = $draftIsA -eq $false
    [pscustomobject]@{ Ok = $ok; Detail = "entry B still carries A's draft: draftIsA=$draftIsA len=$(Field $a 'draftLen' '?')" }
}

Add-EvidenceCheck 'defect:preview-stale-chips-overprint' @('A-text-text.chipsVisible', 'A-text-text.teachVisible', 'A-text-text.chips') {
    $chipsVisible = ConvertTo-ProbeBool $a 'chipsVisible'
    $teachVisible = ConvertTo-ProbeBool $a 'teachVisible'
    $ok = ($null -ne $chipsVisible) -and ($null -ne $teachVisible) -and -not ($chipsVisible -and $teachVisible)
    [pscustomobject]@{ Ok = $ok; Detail = "entry B: leftover chips over the teach row: chips=$chipsVisible teach=$teachVisible ($(Field $a 'chips' '?'))" }
}

Add-EvidenceCheck 'defect:preview-chip-fires-unpinned' @('B-chip-unpinned.fired') {
    $fired = ConvertTo-InvariantDouble (Field $b 'fired' '')
    $ok = $fired -eq 0
    [pscustomobject]@{ Ok = $ok; Detail = "leftover chip fired while unpinned: fired=$fired" }
}

Add-EvidenceCheck 'defect:preview-saveasnew-wrong-text' @('B-chip-unpinned.store', 'C-accumulate.saved') {
    $ok = (Field $b 'store' '?') -eq '0' -and (Field $c 'saved' '?') -eq 'True'
    [pscustomobject]@{ Ok = $ok; Detail = "save as new: unpinned writes=$(Field $b 'store' '?'), current draft and saved state=$(Field $c 'saved' '?')" }
}

Add-EvidenceCheck 'defect:preview-handler-accumulation' @('C-accumulate.clicksFired', 'C-accumulate.store') {
    $clicks = ConvertTo-InvariantDouble (Field $c 'clicksFired' '')
    $ok = $clicks -eq 1
    [pscustomobject]@{ Ok = $ok; Detail = "one chip click after 5 pins fired: $clicks handlers (store delta $(Field $c 'store' '?'))" }
}

Add-EvidenceCheck 'defect:preview-chip-clicks-dead' @('C-accumulate.clicked', 'C-accumulate.clicksFired') {
    $clickedC = ConvertTo-ProbeBool $c 'clicked'
    $clicks = ConvertTo-InvariantDouble (Field $c 'clicksFired' '')
    $ok = ($clickedC -eq $true) -and ($clicks -gt 0)
    [pscustomobject]@{ Ok = $ok; Detail = "pinned chip click raised but WorkbenchAction never fired (sender is the row, not the button): clicked=$clickedC fired=$clicks" }
}

Add-EvidenceCheck 'defect:preview-chip-cross-kind' @('D-text-image-link.fired', 'D-text-image-link.linkChips') {
    $crossFired = ConvertTo-InvariantDouble (Field $d 'fired' '')
    $linkChips = Field $d 'linkChips' ''
    $ok = ($crossFired -ge 0) -and ($linkChips.Length -gt 0) -and -not (($crossFired -ge 1) -and ($linkChips -eq 'copy-image'))
    [pscustomobject]@{ Ok = $ok; Detail = "link preview keeps the image chip and it fires: chips=$linkChips fired=$crossFired" }
}

$burst = Get-Step 'burst'
$scale = ConvertTo-InvariantDouble (Field $burst 'scale' '-1')
$ok = (Field $burst 'n' '-1') -eq '1' -and [math]::Abs($scale - 2.44140625) -lt 0.0001
Add-Check 'flow:preview-wheel-burst' $(if ($ok) { 'PASS' } else { 'FAIL' }) "4 ticks in one frame: scale=$scale, layouts=$(Field $burst 'n' '?')"

Add-EvidenceCheck 'defect:preview-stale-zoom' @('E-image-image.scale', 'E-image-image.origin', 'E-image-image.originAfterPan') {
    $eScale = ConvertTo-InvariantDouble (Field $e 'scale' '')
    $eOrigin = Field $e 'origin' ''
    $ok = ([math]::Abs($eScale - 1) -le 0.001) -and ($eOrigin -eq '0.000;0.000')
    [pscustomobject]@{ Ok = $ok; Detail = "next image preview opens with the last zoom/pan: scale=$eScale origin=$eOrigin (pan left $(Field $e 'originAfterPan' '?'))" }
}

Add-EvidenceCheck 'defect:preview-pin-glyph-stale' @('F-forced.pinnedAfterRemove', 'F-forced.glyph') {
    $fPinned = ConvertTo-ProbeBool $f 'pinnedAfterRemove'
    $fGlyph = Field $f 'glyph' ''
    $ok = ($null -ne $fPinned) -and ($fGlyph.Length -gt 0) -and ($fPinned -or ($fGlyph -ne 'full'))
    [pscustomobject]@{ Ok = $ok; Detail = "after forced takedown the glyph still reads full: pinned=$fPinned glyph=$fGlyph" }
}

Add-EvidenceCheck 'defect:preview-meta-missing' @('F-forced.whenVisible', 'F-forced.kindVisible') {
    $whenVisible = ConvertTo-ProbeBool $f 'whenVisible'
    $kindVisible = ConvertTo-ProbeBool $f 'kindVisible'
    $ok = ($whenVisible -eq $true) -and ($kindVisible -eq $true)
    [pscustomobject]@{ Ok = $ok; Detail = "unpinned preview after a forced takedown lost its meta row: when=$whenVisible kind=$kindVisible" }
}

Add-EvidenceCheck 'defect:preview-pin-click-inverted' @('F-forced.pinnedBefore', 'F-forced.glyphBeforeClick', 'F-forced.pinnedAfterClick') {
    $pinnedBefore = ConvertTo-ProbeBool $f 'pinnedBefore'
    $pinnedAfter = ConvertTo-ProbeBool $f 'pinnedAfterClick'
    $glyphBefore = Field $f 'glyphBeforeClick' ''
    $ok = ($null -ne $pinnedBefore) -and ($null -ne $pinnedAfter) -and ($glyphBefore.Length -gt 0) -and
        ($pinnedBefore -or ($glyphBefore -ne 'full') -or (-not $pinnedAfter))
    [pscustomobject]@{ Ok = $ok; Detail = "glyph said pinned but the first click pins (inverted): before=$pinnedBefore glyph=$glyphBefore after=$pinnedAfter" }
}

Add-EvidenceCheck 'defect:preview-esc-no-exit' @('G-esc-dblclick.editStillVisible') {
    $editStill = ConvertTo-ProbeBool $g 'editStillVisible'
    $ok = $editStill -eq $false
    [pscustomobject]@{ Ok = $ok; Detail = "Esc in the edit box left it editing: editStillVisible=$editStill" }
}

Add-EvidenceCheck 'defect:preview-dblclick-no-reset' @('G-esc-dblclick.square', 'G-esc-dblclick.size', 'G-esc-dblclick.scaleAfterDblClick') {
    $gScale = ConvertTo-InvariantDouble (Field $g 'scaleAfterDblClick' '')
    $ok = (Field $g 'square' '?') -eq 'True' -and (Field $g 'size' '?') -eq '112.0x112.0'
    [pscustomobject]@{ Ok = $ok; Detail = "double-click square: $(Field $g 'size' '?'), scale $gScale" }
}

# --- feature: the pinned preview drags by its body, and keeps its place -------
$h = if ($LocalInput) { Get-Step 'H-local-move' } else { Get-Step 'H-window-drag' }
function Steps-XY([string]$Text) {
    if ($Text -eq '?') { return @() }
    return $Text -split ';'
}
$xy0 = Steps-XY (Field $h 'xy0' '?')
$xy1 = Steps-XY (Field $h 'xy1' '?')
$xy2 = Steps-XY (Field $h 'xy2' '?')
$ok = $false
$detail = 'no H-window-drag step line'
if (($xy0.Count -eq 2) -and ($xy1.Count -eq 2)) {
    $dx = [int]$xy1[0] - [int]$xy0[0]
    $dy = [int]$xy1[1] - [int]$xy0[1]
    $ok = ([math]::Abs($dx) -ge 20) -and ([math]::Abs($dy) -ge 15) -and (Field $h 'pinned' '?') -eq 'True'
    $detail = "pinned preview moved ${dx};${dy} px"
    if (!$LocalInput) {
        $ok = $ok -and (Field $h 'pressed' '?') -eq 'True' -and (Field $h 'moved' '?') -eq 'True'
        $detail += ", local pointer/capture/pan $(Field $h 'start' '?') -> $(Field $h 'move' '?')"
    }
}
$dragged = $ok
$moveCheck = if ($LocalInput) { 'flow:preview-pin-local-move' } else { 'flow:preview-pin-drag' }
Add-Check $moveCheck $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

$ok = $false
$detail = 'no H-window-drag step line'
if (($xy1.Count -eq 2) -and ($xy2.Count -eq 2)) {
    $rx = [int]$xy2[0] - [int]$xy1[0]
    $ry = [int]$xy2[1] - [int]$xy1[1]
    $ok = $dragged -and ([math]::Abs($rx) -le 3) -and ([math]::Abs($ry) -le 3)
    $detail = "re-show kept the moved position (drift ${rx};${ry} px)"
}
Add-Check "$moveCheck-persists" $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

return $script:Checks
