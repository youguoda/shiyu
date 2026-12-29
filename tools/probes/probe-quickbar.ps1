# probe-quickbar.ps1 - quick paste via the narrow bar (ticket 15 / ticket 26).
#
# The retired 460-DIP QuickBarWindow is gone: the "quickbar" probe command now
# opens the 384-DIP narrow bar in paste mode (App.DebugProbes.cs case
# "quickbar" -> ShowQuickPaste) and that same bar is what run-all lists. The
# locator and the geometry below therefore use the current 384-DIP width; a
# stale 460-DIP target would time out at 100/125/175/200% and, at 150%, would
# falsely match 384*1.5 = 576px through the retired 460*1.25 = 575px
# candidate in lib.ps1's scale table and inflate every DIP reading ~1.25x.
#
# Checks:
#   - the seeded history is listed (realized BarCard ListBoxItems)
#   - defect: the main row text is the smallest type on the surface - it
#     falls back to the system default 12 DIP while its own meta line is 14
#     (review 3.7 P0), or in the merged bar below its 12-DIP caption.
#     Measured as line-box heights in DIP inside the first realized card: the
#     body uses Type.Content (18 DIP, Line.Content 31) and the meta/caption
#     uses Type.Caption (12 DIP, line box ~16). A 12-DIP fallback yields a
#     ~16-DIP line box; the body must be taller than the caption and >= 17.
#   - defect: the Enter target is nearly invisible - the selected row
#     carries no token-accent marking, only the Aero2 focus look (review
#     3.7 P0). Posted VK_DOWN moves the selection to row 2 first; the merged
#     bar marks selection with a 2-DIP Brush.Accent ring, so token-accent
#     pixels inside the second realized row prove the marking is present.
#
# ASCII only (see lib.ps1 header). No Enter is ever posted - Enter pastes
# into whatever was foreground.

param([string]$Exe = '')

. (Join-Path $PSScriptRoot 'lib.ps1')

if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks

$dataDir = Join-Path $env:TEMP 'shiyu-probe-run\quickbar'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null

$VK_DOWN = 0x28
$p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd 'quickbar'
try {
    # The merged quickbar is the narrow bar: 384 DIP (BarWindow.xaml Width=384).
    $hwnd = Wait-ProbeWindow $p.Id 384
    if ($hwnd -eq [IntPtr]::Zero) {
        Add-Check 'window:quickbar-found' 'FAIL' 'no 384-DIP window of the probe pid'
        return $script:Checks
    }
    Add-Check 'window:quickbar-found' 'PASS' ("hwnd={0}" -f $hwnd)
    Move-WindowToProbeSpot $hwnd 4
    Start-Sleep -Milliseconds 1200

    $rect = Get-WindowRectInfo $hwnd 384
    $win = $null
    foreach ($w in (Get-UiaWindowsOfPid $p.Id)) {
        $r = $w.Current.BoundingRectangle
        if ([Math]::Abs($r.Width - 384 * $rect.Scale) -le 20) { $win = $w; break }
    }
    $tree = if ($win) { Get-UiaTree $win } else { @() }

    $items = @($tree | Where-Object { $_.Type -eq 'ListItem' } | Sort-Object T)
    Add-Check 'data:quickbar-rows' `
        $(if ($items.Count -ge 5) { 'PASS' } else { 'FAIL' }) `
        ("list items realized: {0} (seeded 17)" -f $items.Count)

    # --- defect: main text smaller than its own meta ------------------------
    # The merged bar's card template (BarWindow.xaml) puts the body in an
    # EntryBodyText (Type.Content, Line.Content) and the meta/time in a
    # HandoverText (Type.Caption). Scan the first realized card row and pick
    # the tallest Text as the body and the shortest as the meta/caption,
    # instead of assuming the old quickbar's global element order.
    $card = $items | Select-Object -First 1
    $texts = @()
    if ($card) {
        $texts = @($tree | Where-Object {
            $_.Type -eq 'Text' -and $_.W -gt 0 -and $_.H -gt 0 -and
            $_.L -ge $card.L -and $_.T -ge $card.T -and
            ($_.L + $_.W) -le ($card.L + $card.W) -and ($_.T + $_.H) -le ($card.T + $card.H) })
    }
    if ($texts.Count -ge 2) {
        $main = $texts | Sort-Object H -Descending | Select-Object -First 1
        $meta = $texts | Sort-Object H | Select-Object -First 1
        $mainH = [Math]::Round($main.H / $rect.Scale, 1)
        $metaH = [Math]::Round($meta.H / $rect.Scale, 1)
        $detail = ("row 1 body line box {0} DIP, meta line box {1} DIP (Type.Content 18 -> ~31; 12-DIP fallback ~16)" -f $mainH, $metaH)
        if ($mainH -lt 17.0 -or $mainH -le $metaH) {
            Add-Check 'defect:quickbar-tiny-main-text' 'FAIL' $detail
        } else {
            Add-Check 'defect:quickbar-tiny-main-text' 'PASS' $detail
        }
    } else {
        Add-Check 'defect:quickbar-tiny-main-text' 'FAIL' 'row text elements not found'
    }

    # --- defect: invisible selection ---------------------------------------
    if ($items.Count -ge 2) {
        Send-ProbeKey $hwnd $VK_DOWN -Extended
        Start-Sleep -Milliseconds 500
        Send-ProbeKey $hwnd $VK_DOWN -Extended -KeyUp
        Start-Sleep -Milliseconds 500

        $shot = Get-WindowShot $hwnd
        if ($shot) { [void](Save-Shot $shot 'quickbar-selection') }
        $row2 = $items[1]
        $rl = $row2.L - $rect.L; $rt = $row2.T - $rect.T
        $rw = $row2.W; $rh = $row2.H
        if ($shot -and $rw -gt 0 -and $rh -gt 0) {
            $nLight = [Shiyu.Probe.Pixels]::CountColor($shot, $rl, $rt, $rw, $rh, $AccentLight, 40)
            $nDark  = [Shiyu.Probe.Pixels]::CountColor($shot, $rl, $rt, $rw, $rh, $AccentDark, 40)
            $accentPx = [Math]::Max($nLight, $nDark)
            $detail = ("selected row 2 at {0},{1} {2}x{3}px carries {4} accent pixels (Aero2 blue is not the token accent)" -f `
                $rl, $rt, $rw, $rh, $accentPx)
            if ($accentPx -lt 40) {
                Add-Check 'defect:quickbar-invisible-selection' 'FAIL' $detail
            } else {
                Add-Check 'defect:quickbar-invisible-selection' 'PASS' $detail
            }
        } else {
            Add-Check 'defect:quickbar-invisible-selection' 'FAIL' 'screenshot failed'
        }
    } else {
        Add-Check 'defect:quickbar-invisible-selection' 'SKIP' 'fewer than two rows realized'
    }

    # close the surface politely (Esc); never Enter - Enter pastes
    Send-ProbeKey $hwnd 0x1B
    Start-Sleep -Milliseconds 300
    Send-ProbeKey $hwnd 0x1B -KeyUp
} finally {
    Stop-ProbeApp $p
}

return $script:Checks
