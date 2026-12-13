# probe-panel-templates.ps1 - the translation panel picks prompt templates the way the
# reverse input box does: a chip that opens the full list (user request 2026-10-09; the
# chip used to step to the next template on every click).
#
# The panel never takes focus, so its list grows inside the panel instead of a popup
# (a popup's click-outside-to-close leans on mouse capture, which a background thread
# does not fully get). The DEBUG command "panel-templates" (with SHIYU_FAKE_BACKEND=1: a
# deterministic "[EN] " + text, no network) opens the panel, clicks the chip, picks
# another template, then reopens the list and presses Esc.
#
# Then it opens the panel on a single word (user request 2026-10-13: a word had no chip,
# so no way to switch templates). The same switch gives a fake dictionary that counts
# its lookups, also without network. It moves to a rewrite template and back, then opens
# a new word under the rewrite template and moves back once more.
#
# Checks:
#   - flow:panel-template-chip       the chip shows (the seed's own-key backend runs templates)
#   - flow:panel-template-list       the chip opens a list of every template, the current one ticked
#   - flow:panel-template-pick       picking one closes the list, switches the chip, keeps the panel
#   - flow:panel-template-escape     Esc with the list open closes the list, not the panel
#   - flow:panel-edit-result         editor owns Esc and only edits a snapshot
#   - flow:panel-autohide            controlled foreground changes on a live, settled panel
#   - flow:panel-stop-handoff        late callbacks cannot clear the newer run or its stopped text
#   - flow:reverse-editor            editor handoff keeps the source and target without pasting
#   - flow:reverse-escape            IME and the template menu get first refusal
#   - flow:panel-word-chip           a single word keeps the chip and the dictionary layout
#                                    (head word and card, no original block, no footer speak)
#   - flow:panel-word-rewrite-layout a rewrite template lays the word out like a sentence (no
#                                    head word, no card, original back); switching back brings
#                                    the card back without a second lookup
#   - flow:panel-word-card-on-demand a word opened under a rewrite template is not looked up;
#                                    switching to a translation template looks it up once
#   - flow:panel-dictionary-cancel   change, rewrite, stop and dismissal cancel the right request
#   - flow:panel-dictionary-resume   resume the missing stage only and ignore stale completions
#   - flow:panel-swap-*              ten swaps, reversed completions and stale save clicks
#
# ASCII only (see lib.ps1 header).

param([string]$Exe = '')

. (Join-Path $PSScriptRoot 'lib.ps1')

if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks

$dataDir = Join-Path $env:TEMP 'shiyu-probe-run\panel-templates'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dataDir 'panel-templates.log'
Remove-Item $log -ErrorAction SilentlyContinue

$p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd 'panel-templates' -ExtraEnv @{ SHIYU_FAKE_BACKEND = '1' }
try {
    $deadline = (Get-Date).AddSeconds(40)
    while (-not (Test-Path $log) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
} finally {
    if ($p) { Stop-ProbeApp $p }
}

if (-not (Test-Path $log)) {
    Add-Check 'flow:panel-template-chip' 'FAIL' 'the command wrote no log within 40s'
    return $script:Checks
}

$lines = @{}
foreach ($line in Get-Content $log) {
    if ($line -match '^([\w-]+)\|(.*)$') {
        $fields = @{}
        foreach ($pair in $Matches[2].Split('|')) {
            $kv = $pair.Split('=', 2)
            $fields[$kv[0]] = $kv[1]
        }
        $lines[$Matches[1]] = $fields
    }
}

$chip = $lines['chip']
$ok = $chip -and $chip['visible'] -eq 'True'
Add-Check 'flow:panel-template-chip' $(if ($ok) { 'PASS' } else { 'FAIL' }) $(if ($chip) { "chip visible: {0}" -f $chip['visible'] } else { 'no chip line' })

$list = $lines['list']
$ok = $list -and $list['visible'] -eq 'True' -and $list['rows'] -eq $list['templates'] -and $list['ticked'] -eq '1'
$detail = if ($list) { "visible {0}, {1} rows for {2} templates, ticked {3}" -f $list['visible'], $list['rows'], $list['templates'], $list['ticked'] } else { 'no list line' }
Add-Check 'flow:panel-template-list' $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

$picked = $lines['picked']
$ok = $picked -and $picked['listVisible'] -eq 'False' -and $picked['switched'] -eq 'True' -and $picked['panelVisible'] -eq 'True'
$detail = if ($picked) { "list visible {0}, switched {1}, panel visible {2}" -f $picked['listVisible'], $picked['switched'], $picked['panelVisible'] } else { 'no picked line' }
Add-Check 'flow:panel-template-pick' $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

$escape = $lines['escape']
$ok = $escape -and $escape['listWasOpen'] -eq 'True' -and $escape['listVisible'] -eq 'False' -and $escape['panelVisible'] -eq 'True'
$detail = if ($escape) { "list was open {0}, list visible {1}, panel visible {2}" -f $escape['listWasOpen'], $escape['listVisible'], $escape['panelVisible'] } else { 'no escape line' }
Add-Check 'flow:panel-template-escape' $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

$editor = $lines['editor']
$ok = $editor -and $editor['selection'] -eq 'True' -and $editor['unchanged'] -eq 'True' -and $editor['yielded'] -eq 'True'
Add-Check 'flow:panel-edit-result' $(if ($ok) { 'PASS' } else { 'FAIL' }) 'editing the selection leaves the source intact; foreground refresh cannot steal Esc'

$fg = $lines['foreground']
$ok = $fg -and $fg['origin'] -eq 'True' -and $fg['pinned'] -eq 'True' -and $fg['hovered'] -eq 'True' -and $fg['hidden'] -eq 'True' -and $fg['failed'] -eq 'True'
Add-Check 'flow:panel-autohide' $(if ($ok) { 'PASS' } else { 'FAIL' }) 'success and failure stay on source; hide only on a different external foreground without pin or hover'
$ok = $fg -and $fg['busy'] -eq 'True' -and $fg['stopped'] -eq 'True'
Add-Check 'flow:panel-stop-handoff' $(if ($ok) { 'PASS' } else { 'FAIL' }) 'late previous run ignored; stop preserves partial output without logging'

$reverse = $lines['reverseEditor']
$ok = $reverse -and $reverse['opened'] -eq 'True' -and $reverse['closed'] -eq 'True' -and $reverse['lost'] -eq 'True' -and $reverse['quiet'] -eq 'True'
Add-Check 'flow:reverse-editor' $(if ($ok) { 'PASS' } else { 'FAIL' }) 'keep input, result and target; no copy/paste; log once on normal focus loss'
$ok = $reverse -and $reverse['ime'] -eq 'True' -and $reverse['menu'] -eq 'True'
Add-Check 'flow:reverse-escape' $(if ($ok) { 'PASS' } else { 'FAIL' }) 'IME and menu take precedence over panel Esc'

function Layout($step) {
    $s = $lines[$step]
    if (-not $s) { return "no $step line" }
    "{0}: chip {1}, head word {2}, original {3}, card {4}, speak {5}, lookups {6}" -f `
        $step, $s['chip'], $s['header'], $s['original'], $s['card'], $s['speak'], $s['lookups']
}

# A word laid out as a dictionary entry: head word and card, no original block, no footer speak.
function IsWordLayout($s) {
    $s -and $s['header'] -eq 'True' -and $s['card'] -eq 'True' -and $s['original'] -eq 'False' -and $s['speak'] -eq 'False'
}

# A word laid out as a sentence: original block and footer speak, no head word, no card.
function IsSentenceLayout($s) {
    $s -and $s['header'] -eq 'False' -and $s['card'] -eq 'False' -and $s['original'] -eq 'True' -and $s['speak'] -eq 'True'
}

$word = $lines['word']
$ok = (IsWordLayout $word) -and $word['chip'] -eq 'True' -and $word['lookups'] -eq '1'
Add-Check 'flow:panel-word-chip' $(if ($ok) { 'PASS' } else { 'FAIL' }) (Layout 'word')

$rewrite = $lines['rewrite']
$back = $lines['back']
$ok = (IsSentenceLayout $rewrite) -and $rewrite['chip'] -eq 'True' `
    -and (IsWordLayout $back) -and $back['lookups'] -eq '1'
Add-Check 'flow:panel-word-rewrite-layout' $(if ($ok) { 'PASS' } else { 'FAIL' }) ("{0}; {1}" -f (Layout 'rewrite'), (Layout 'back'))

$freshRewrite = $lines['fresh-rewrite']
$freshBack = $lines['fresh-back']
$ok = (IsSentenceLayout $freshRewrite) -and $freshRewrite['lookups'] -eq '1' `
    -and (IsWordLayout $freshBack) -and $freshBack['lookups'] -eq '2'
Add-Check 'flow:panel-word-card-on-demand' $(if ($ok) { 'PASS' } else { 'FAIL' }) ("{0}; {1}" -f (Layout 'fresh-rewrite'), (Layout 'fresh-back'))

$dict = $lines['dictionary']
$ok = $dict -and $dict['changed'] -eq 'True' -and $dict['hidden'] -eq 'True' -and $dict['paused'] -eq 'True' `
    -and $dict['stopped'] -eq 'True' -and $dict['closed'] -eq 'True'
$detail = if ($dict) { "change {0}, rewrite {1}, pause examples {2}, stop {3}, close {4}" -f $dict['changed'], $dict['hidden'], $dict['paused'], $dict['stopped'], $dict['closed'] } else { 'no dictionary line' }
Add-Check 'flow:panel-dictionary-cancel' $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

$ok = $dict -and $dict['reused'] -eq 'True' -and $dict['localFirst'] -eq 'True' -and $dict['guarded'] -eq 'True' -and $dict['resumed'] -eq 'True'
$detail = if ($dict) { "same word {0}, local first {1}, stale ignored {2}, resumed examples {3}" -f $dict['reused'], $dict['localFirst'], $dict['guarded'], $dict['resumed'] } else { 'no dictionary line' }
Add-Check 'flow:panel-dictionary-resume' $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail

$swaps = $lines['swaps']
foreach ($key in 'directions','cancelled','winner','once','restart') {
    $ok = $swaps -and $swaps[$key] -eq 'True'
    $detail = if (-not $swaps) { 'no swaps line' } elseif ($swaps['error']) { $swaps['error'] } else { "ten swaps: $key=$($swaps[$key])" }
    Add-Check "flow:panel-swap-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail
}

return $script:Checks
