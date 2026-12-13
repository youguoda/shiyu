# probe-settings.ps1 - the settings window (ticket 15).
#
# Opens the settings deep-linked to the theme item (SHIYU_PROBE_ITEM), so
# the page carrying a segmented control with a CHECKED chip is on screen.
#
# Verify the selected control through UIA and measure its own WPF rendering.
# PrintWindow sometimes returns a blank client with only the app icon.
#
# Checks:
#   - defect: the checked segment's text contrast < 4.5:1 (review 3.9 P0 -
#     the implicit TextBlock style forces Brush.Text over the accent fill)
#
# ASCII only (see lib.ps1 header).

param([string]$Exe = '')

. (Join-Path $PSScriptRoot 'lib.ps1')

if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks

$dataDir = Join-Path $env:TEMP 'shiyu-probe-run\settings'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dataDir -AppBin (Split-Path -Parent $Exe) | Out-Null
$chipPath = Join-Path $dataDir 'settings-theme-chip.png'
$pagePath = Join-Path $dataDir 'settings-theme.png'
Remove-Item $chipPath,$pagePath -ErrorAction SilentlyContinue
$shot = $null

$p = Start-ProbeApp -Exe $Exe -DataDir $dataDir -Cmd 'settings' -Item 'theme'
try {
    $hwnd = Wait-ProbeWindow $p.Id 880
    if ($hwnd -eq [IntPtr]::Zero) {
        Add-Check 'window:settings-found' 'FAIL' 'no 880-DIP window of the probe pid'
        return $script:Checks
    }
    Add-Check 'window:settings-found' 'PASS' ("hwnd={0}" -f $hwnd)
    Move-WindowToProbeSpot $hwnd 2
    Start-Sleep -Milliseconds 1800   # deep-link pulse + settle

    $themeLabels = @(
        (New-Zh @(0x8DDF,0x968F,0x7CFB,0x7EDF)),
        (New-Zh @(0x6D45,0x8272)),
        (New-Zh @(0x6DF1,0x8272))
    )
    $navWin = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    $navTree = Get-UiaTree $navWin
    $checked = @($navTree | Where-Object {
        $_.Name -in $themeLabels -and (Test-UiaToggled $_) -and -not $_.Element.Current.IsOffscreen
    })
    if ($checked.Count -ne 1 -or -not (Test-Path $chipPath)) {
        Add-Check 'defect:settings-segment-contrast' 'FAIL' `
            "checked theme control missing or not visible (visible checked controls: $($checked.Count))"
        return $script:Checks
    }
    Copy-Item $pagePath -Destination $script:ProbeResultRoot -Force
    $shot = [System.Drawing.Bitmap]::new($chipPath)
    $blob = [Shiyu.Probe.Pixels]::AccentBlob($shot, @($AccentLight + $AccentDark), 90)
    if ($blob[0] -ne 1 -or $blob[5] -lt ($shot.Width * $shot.Height / 2)) {
        Add-Check 'defect:settings-segment-contrast' 'FAIL' `
            'no solid accent fill on the selected theme control'
        return $script:Checks
    }

    $bg = @($blob[6], $blob[7], $blob[8])
    $inset = 3  # 2 DIP at RenderToPng's 1.5x scale
    $text = @([Shiyu.Probe.Pixels]::InkCoreColor($shot,
        $blob[1] + $inset, $blob[2] + $inset, $blob[3] - 2 * $inset, $blob[4] - 2 * $inset, $bg, 90))
    if ($text[0] -lt 0) {
        Add-Check 'defect:settings-segment-contrast' 'FAIL' 'no ink inside the checked chip'
        return $script:Checks
    }
    $ratio = Get-ContrastRatio $text $bg
    $detail = ("visible UIA control; WPF chip {0}x{1}px; bg rgb={2}; text rgb={3}; contrast {4:N2}:1" -f `
        $blob[3], $blob[4], ($bg -join ','), ($text -join ','), $ratio)
    if ($ratio -lt 4.5) {
        Add-Check 'defect:settings-segment-contrast' 'FAIL' $detail
    } else {
        Add-Check 'defect:settings-segment-contrast' 'PASS' $detail
    }

    # Ticket 27 / U-29: the nav buttons (panel content, and collapsed to
    # glyphs under 760 DIP), the search box and the settings-card icons must
    # all carry names. Assert a few known ones, then sweep: every interactive
    # element on the page must be named - an unnamed control is one Narrator
    # reads as "button".
    $wanted = @(
        (New-Zh @(0x5E38,0x89C4)),              # nav: general
        (New-Zh @(0x5FEB,0x6377,0x952E)),       # nav: hotkeys
        (New-Zh @(0x5173,0x4E8E)),              # nav: about
        (New-Zh @(0x641C,0x7D22,0x8BBE,0x7F6E)),# search box
        (New-Zh @(0x4E3B,0x9898))               # theme card icon named its label
    )
    $nameMiss = @()
    foreach ($want in $wanted) {
        if (-not ($navTree | Where-Object { $_.Name -eq $want })) { $nameMiss += $want }
    }
    Add-Check 'a11y:settings-known-names' `
        $(if ($nameMiss.Count -eq 0) { 'PASS' } else { 'FAIL' }) `
        ("{0} of {1} known names found" -f ($wanted.Count - $nameMiss.Count), $wanted.Count)

    # ScrollBar template parts (9-px RepeatButtons) are excluded: their peers
    # belong to the scroll bar as a whole, which UIA already exposes.
    $interactive = @($navTree | Where-Object {
        $_.Type -in @('Button','CheckBox','RadioButton','ComboBox','ListItem','TabItem') `
        -and $_.ClassName -ne 'RepeatButton' })
    $unnamed = @($interactive | Where-Object { [string]::IsNullOrWhiteSpace($_.Name) })
    Add-Check 'a11y:settings-all-controls-named' `
        $(if ($unnamed.Count -eq 0) { 'PASS' } else { 'FAIL' }) `
        ("{0} interactive elements, {1} unnamed" -f $interactive.Count, $unnamed.Count)
} finally {
    if ($shot) { $shot.Dispose() }
    Stop-ProbeApp $p
}

return $script:Checks
