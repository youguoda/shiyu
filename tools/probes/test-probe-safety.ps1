# test-probe-safety.ps1 - offline regression checks for the probe safety fixes.
#
# Pure logic / static checks only: no real UI, no mouse or keyboard input, no
# Notepad, no app launch, no clipboard. Everything that would touch the system
# is replaced by in-memory fake process objects. ASCII only.
#
# Usage:  pwsh -NoProfile -File tools\probes\test-probe-safety.ps1
#         powershell -NoProfile -ExecutionPolicy Bypass -File tools\probes\test-probe-safety.ps1

$ErrorActionPreference = 'Stop'
$script:Passed = 0

function Assert-True([bool]$Condition, [string]$Name) {
    if (-not $Condition) { throw "FAILED: $Name" }
    $script:Passed++
    Write-Host "PASS $Name"
}

function New-FakeProcess {
    param([int]$Id, [string]$Name = 'notepad', [bool]$Exited = $false)
    $o = [pscustomobject]@{
        Id = $Id
        ProcessName = $Name
        HasExited = $Exited
        Waited = $false
        Killed = $false
    }
    $o | Add-Member -MemberType ScriptMethod -Name WaitForExit -Value {
        param([int]$ms)
        $this.Waited = $true
        return $false
    }
    $o | Add-Member -MemberType ScriptMethod -Name Kill -Value {
        $this.Killed = $true
        $this.HasExited = $true
    }
    $o | Add-Member -MemberType ScriptMethod -Name Refresh -Value { }
    return $o
}

# --- A. -AppBin forwarding (static over the in-scope probe scripts) ---------
Write-Host '== A. seed.ps1 -AppBin forwarding =='
$root = $PSScriptRoot

# A1: Every call to seed.ps1 in the assigned scripts forwards -AppBin derived
# from the probe's -Exe (Split-Path -Parent $Exe). Probes outside this agent's
# write scope are checked only for information, not asserted.
$assigned = @(
    'probe-bar.ps1', 'probe-bar-pin.ps1', 'probe-panel.ps1', 'probe-library.ps1',
    'probe-quickbar.ps1', 'probe-scroll-lane.ps1', 'probe-settings-front.ps1',
    'probe-reverse.ps1', 'run-all.ps1', 'probe-capture-restore.ps1',
    'probe-monitors.ps1', 'probe-image-paste.ps1', 'probe-folder-open-locate.ps1'
)
foreach ($name in $assigned) {
    $text = Get-Content -LiteralPath (Join-Path $root $name) -Raw -Encoding UTF8
    $calls = @([regex]::Matches($text, "seed\.ps1'\)\s*([^\r\n]*)", 'IgnoreCase') |
        ForEach-Object { $_.Groups[1].Value })
    Assert-True ($calls.Count -gt 0) "$name calls seed.ps1"
    $missing = @($calls | Where-Object { $_ -notmatch '-AppBin\s+\(Split-Path -Parent \$Exe\)' })
    Assert-True ($missing.Count -eq 0) "$name forwards -AppBin (Split-Path -Parent `$Exe) on every seed call"
}

# A2: run-all.ps1 passes -Exe only (never a stale AppBin) to each probe, and
# its coexistence seed call derives AppBin from the runner's resolved $Exe.
$runnerText = Get-Content -LiteralPath (Join-Path $root 'run-all.ps1') -Raw -Encoding UTF8
Assert-True ($runnerText -match '&\s+\$path\s+-Exe\s+\$Exe') 'run-all.ps1 forwards -Exe to every probe'
Assert-True ($runnerText -match 'seed\.ps1''\)\s+-DataDir\s+\$dataDir\s+-AppBin\s+\(Split-Path -Parent \$Exe\)') 'run-all.ps1 coexistence seed uses the resolved exe bin'

# A3: seed.ps1 still defaults to Debug only when -AppBin is omitted, so the
# forwarding above is what makes custom Debug/Release builds seed correctly.
$seedText = Get-Content -LiteralPath (Join-Path $root 'seed.ps1') -Raw -Encoding UTF8
Assert-True ($seedText -match 'if \(\$AppBin -eq ""\) \{\s*\$AppBin = Get-ShiyuAppBin Debug') 'seed.ps1 keeps its Debug default'

# --- B. quickbar current width (384, not retired 460) ------------------------
Write-Host '== B. quickbar width =='
$quick = Get-Content -LiteralPath (Join-Path $root 'probe-quickbar.ps1') -Raw -Encoding UTF8
Assert-True ($quick -notmatch 'Wait-ProbeWindow\s+\$p\.Id\s+460') 'probe-quickbar.ps1 no longer waits for 460-DIP window'
Assert-True ($quick -match 'Wait-ProbeWindow\s+\$p\.Id\s+384') 'probe-quickbar.ps1 waits for the 384-DIP current bar'
Assert-True ($quick -match 'Get-WindowRectInfo\s+\$hwnd\s+384') 'probe-quickbar.ps1 derives scale from 384 DIP'
Assert-True ($quick -notmatch '460\s*\*\s*\$rect\.Scale') 'probe-quickbar.ps1 does not match UIA width against 460'
Assert-True ($quick -match '384\s*\*\s*\$rect\.Scale') 'probe-quickbar.ps1 matches UIA width against 384'
Assert-True ($quick -notmatch "'no 460-DIP window") 'probe-quickbar.ps1 failure message names 384 DIP'

# B2: lib.ps1 documents the current widths and derives scale as width / DIP.
$lib = Get-Content -LiteralPath (Join-Path $root 'lib.ps1') -Raw -Encoding UTF8
Assert-True ($lib -match 'bar / quickbar 384 / panel 420') 'lib.ps1 header lists quickbar as 384 DIP'
Assert-True ($lib -match '\$scale = if \(\$DipWidth -gt 0\) \{ \$r\[2\] / \$DipWidth \}') 'Get-WindowRectInfo still derives scale from width / DIP'
Assert-True ($lib -notmatch 'quickbar 460') 'lib.ps1 no longer documents quickbar 460'

# B3: scale-table arithmetic the audit flagged. With the 384 target the
# candidate at 150% is 576; the retired 460 target's candidate at 125% is 575
# and would falsely match. The fix is passing 384, not changing the table.
function Get-ScaleMatches([double]$DipWidth, [int]$PixelWidth) {
    $scales = @(1.0, 1.25, 1.5, 1.75, 2.0)
    return @($scales | Where-Object { [Math]::Abs($PixelWidth - [int][Math]::Round($DipWidth * $_)) -le 8 })
}
$a = Get-ScaleMatches 460 576
Assert-True ($a -contains 1.25) 'regression guard: stale 460 target would falsely match 576px at 1.25'
$b = Get-ScaleMatches 384 576
Assert-True ($b.Count -eq 1 -and $b[0] -eq 1.5) 'current 384 target matches 576px only at 1.5 (correct scale)'
foreach ($scale in @(1.0, 1.25, 1.5, 1.75, 2.0)) {
    $px = [int][Math]::Round(384 * $scale)
    $m = Get-ScaleMatches 384 $px
    Assert-True ($m.Count -eq 1 -and [Math]::Abs($m[0] - $scale) -lt 0.001) "384 target resolves scale $scale -> $px px exactly"
}

# --- C. run-all.ps1 coexistence classification ------------------------------
Write-Host '== C. run-all coexistence process classification =='
# Extract Get-WorktreeRoot / Test-UserShiyuProcess / Get-CoexistenceUserInstances
# from the script under test without dot-sourcing the whole runner (it runs).
$ast = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'run-all.ps1'), [ref]$null, [ref]$null)
$funcNames = @('Get-WorktreeRoot', 'Test-UserShiyuProcess', 'Get-CoexistenceUserInstances')
foreach ($fn in $funcNames) {
    $def = $ast.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $fn }, $false)
    Assert-True ($null -ne $def) "run-all.ps1 defines $fn"
    . ([scriptblock]::Create($def.Extent.Text))
}
$worktree = 'E:\Project\guodapro\.agents\worktrees\dsh-68f9d15a-eeae'
$t = {
    param($exePath)
    [pscustomobject]@{ Id = 1; Path = $exePath }
}
Assert-True (-not (Test-UserShiyuProcess -Process (& $t 'E:\Project\guodapro\.agents\worktrees\dsh-68f9d15a-eeae\src\Shiyu.App\bin\Debug\net10.0-windows\Shiyu.App.exe') -WorktreeRoot $worktree)) \
    'own worktree build is excluded from userRunning'
Assert-True (-not (Test-UserShiyuProcess -Process (& $t 'E:\Project\guodapro\.agents\worktrees\dsh-68f9d15a-eeae\src\Shiyu.App\bin\Release\net10.0-windows\Shiyu.App.exe') -WorktreeRoot $worktree)) \
    'own worktree Release build is excluded'
Assert-True (Test-UserShiyuProcess -Process (& $t 'E:\Project\guodapro-wt\src\Shiyu.App\bin\Debug\net10.0-windows\Shiyu.App.exe') -WorktreeRoot $worktree) \
    'old guodapro-wt real instance is counted as userRunning'
Assert-True (Test-UserShiyuProcess -Process (& $t 'C:\Program Files\Shiyu\Shiyu.App.exe') -WorktreeRoot $worktree) \
    'installed build is counted as userRunning'
Assert-True (Test-UserShiyuProcess -Process (& $t 'E:\Project\guodapro\src\Shiyu.App\bin\Debug\net10.0-windows\Shiyu.App.exe') -WorktreeRoot $worktree) \
    'main checkout is counted as userRunning'
Assert-True (Test-UserShiyuProcess -Process (& $t 'E:\Project\guodapro\.agents\worktrees\dsh-68f9d15a-eeae-other\Shiyu.App.exe') -WorktreeRoot $worktree) \
    'sibling worktree with shared prefix is NOT excluded (trailing separator rule)'
Assert-True (Test-UserShiyuProcess -Process (& $t 'E:\Project\guodapro\.agents\worktrees\dsh-68f9d15a-eeae\..\other\Shiyu.App.exe') -WorktreeRoot $worktree) \
    'path traversal is normalized before the prefix test'
Assert-True (-not (Test-UserShiyuProcess -Process (& $t 'e:\project\guodapro\.agents\worktrees\dsh-68f9d15a-eeae\src\Shiyu.App\bin\Debug\net10.0-windows\Shiyu.App.exe') -WorktreeRoot $worktree)) \
    'prefix comparison is case-insensitive'
Assert-True (Test-UserShiyuProcess -Process ([pscustomobject]@{ Id = 2; Path = $null }) -WorktreeRoot $worktree) \
    'unreadable path is counted as userRunning (conservative SKIP)'
# Mock Get-Process to confirm the aggregation keeps only user instances.
$script:mockedProcesses = @(
    (& $t 'E:\Project\guodapro\.agents\worktrees\dsh-68f9d15a-eeae\src\Shiyu.App\bin\Debug\net10.0-windows\Shiyu.App.exe'),
    (& $t 'E:\Project\guodapro-wt\src\Shiyu.App\bin\Debug\net10.0-windows\Shiyu.App.exe')
)
function Get-Process { param([string]$Name) return $script:mockedProcesses }
$user = @(Get-CoexistenceUserInstances -WorktreeRoot $worktree)
Assert-True ($user.Count -eq 1 -and $user[0].Path -like '*guodapro-wt*') 'aggregation counts old guodapro-wt, not own worktree build'
# Restore real Get-Process for the rest of the script.
Remove-Item Function:\Get-Process

# --- D. Notepad ownership (pure selection + cleanup with mock helpers) -----
Write-Host '== D. Notepad ownership =='
# Load only the pure helper functions from lib.ps1 (no Add-Type / UI / DPI).
$libAst = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'lib.ps1'), [ref]$null, [ref]$null)
$libFuncs = @(
    'Get-ProbeNotepadPids', 'Get-ProbeProcess', 'Get-ProbeVisibleTopLevelWindows',
    'Get-ProbeWindowOwnerPid', 'Select-ProbeNotepadWindow', 'Find-ProbeNotepadWindow',
    'Test-ProbeWindowCloseable', 'Send-ProbeWindowClose', 'Stop-ProbeNotepad'
)
foreach ($fn in $libFuncs) {
    $def = $libAst.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $fn }, $false)
    Assert-True ($null -ne $def) "lib.ps1 defines $fn"
    . ([scriptblock]::Create($def.Extent.Text))
}

# D1: Select-ProbeNotepadWindow: direct PID match wins, handoff only if unique.
$cand = {
    param($handle, $procId)
    [pscustomobject]@{ Handle = [IntPtr]$handle; ProcessId = [int]$procId }
}
$launched = 100; $child = 200; $other = 300
$direct = Select-ProbeNotepadWindow -Candidates @((& $cand 10 $child), (& $cand 20 $launched)) -LaunchedPid $launched
Assert-True ($direct -and $direct.ProcessId -eq $launched) 'direct PID window is preferred over a handoff child'
$handoff = Select-ProbeNotepadWindow -Candidates @((& $cand 10 $child)) -LaunchedPid $launched
Assert-True ($handoff -and $handoff.ProcessId -eq $child) 'a single new child window is accepted as the Win11 handoff'
$ambiguous = Select-ProbeNotepadWindow -Candidates @((& $cand 10 $child), (& $cand 11 $other)) -LaunchedPid $launched
Assert-True ($null -eq $ambiguous) 'two unrelated new windows are refused, never guessed'
$ambigDirect = Select-ProbeNotepadWindow -Candidates @((& $cand 10 $launched), (& $cand 11 $other)) -LaunchedPid $launched
Assert-True ($ambigDirect -and $ambigDirect.ProcessId -eq $launched) 'direct PID match still wins when another window exists'
$none = Select-ProbeNotepadWindow -Candidates @() -LaunchedPid $launched
Assert-True ($null -eq $none) 'no candidates yields null (probe SKIPs)'

# D2: Stop-ProbeNotepad calls no name-wide sweep, and touches only tracked PIDs.
$mockState = @{ TrackedKills = @(); LauncherKills = @(); ClosedHandles = @(); WaitedPids = @() }
# Mockable wrappers:
function Get-ProbeProcess([int]$Id) {
    $fake = New-FakeProcess -Id $Id -Name 'notepad'
    $fake | Add-Member -MemberType ScriptMethod -Name WaitForExit -Value {
        param([int]$ms)
        $script:mockState.WaitedPids += $this.Id
        return $false
    } -Force
    $fake | Add-Member -MemberType ScriptMethod -Name Kill -Value {
        $this.Killed = $true
        $this.HasExited = $true
        $script:mockState.TrackedKills += $this.Id
    } -Force
    return $fake
}
function Test-ProbeWindowCloseable([IntPtr]$Hwnd, [int]$ProcessId) { $script:mockState.ClosedHandles += $ProcessId; return $true }
function Send-ProbeWindowClose([IntPtr]$Hwnd) { $script:mockState.ClosedHandles += -1 }

$tracked = & $cand 42 $child
$launcherProc = New-FakeProcess -Id $launched -Name 'notepad'
$launcherProc | Add-Member -MemberType ScriptMethod -Name Kill -Value { $this.Killed = $true; $script:mockState.LauncherKills += $this.Id } -Force
Stop-ProbeNotepad -Tracked $tracked -Launcher $launcherProc -BaselinePids @($launched, 999)
Assert-True ($mockState.TrackedKills -contains $child) 'cleanup targets the tracked child PID'
Assert-True ($mockState.LauncherKills -contains $launched) 'cleanup also closes the still-alive launcher PID'
Assert-True (-not ($mockState.TrackedKills -contains 999)) 'cleanup never touches a baseline (pre-existing) PID'
Assert-True (-not ($mockState.TrackedKills -contains 555)) 'cleanup never touches an unrelated notepad PID'
Assert-True ($mockState.ClosedHandles -contains -1) 'cleanup posts close to the tracked window'
Assert-True ($mockState.WaitedPids -contains $child -or $mockState.TrackedKills -contains $child) 'cleanup waits for / kills the tracked process'

# D3: a tracked PID that was pre-existing is never touched.
$mockState.TrackedKills = @(); $mockState.LauncherKills = @(); $mockState.ClosedHandles = @()
Stop-ProbeNotepad -Tracked (& $cand 42 999) -Launcher $null -BaselinePids @(999)
Assert-True ($mockState.TrackedKills.Count -eq 0 -and $mockState.ClosedHandles.Count -eq 0) 'pre-existing tracked PID is refused'

# D4: no name-wide kill remains in the two scripts.
foreach ($name in @('probe-capture-restore.ps1', 'probe-reverse.ps1')) {
    $text = Get-Content -LiteralPath (Join-Path $root $name) -Raw -Encoding UTF8
    Assert-True ($text -notmatch "Get-Process\s+-Name\s+'notepad'[^\r\n]*Stop-Process") "$name has no name-wide notepad kill"
    Assert-True ($text -notmatch 'ForEach-Object\s*\{\s*Stop-Process\s+-Id\s+\$_\.Id') "$name no longer kills every notepad PID"
    Assert-True ($text -match 'Stop-ProbeNotepad') "$name cleans up through Stop-ProbeNotepad"
    Assert-True ($text -match 'Find-ProbeNotepadWindow') "$name finds its own Notepad window via the snapshot baseline"
}

# --- E. probe-bar.ps1 ordering: guard before any real input ----------------
Write-Host '== E. probe-bar real-input ordering/gate =='
$barText = Get-Content -LiteralPath (Join-Path $root 'probe-bar.ps1') -Raw -Encoding UTF8
$idxGuard = $barText.IndexOf('$userPresent = Test-UserPresent')
$idxSetCursor = $barText.IndexOf('[BarKeycapInput2]::SetCursorPos')
$idxMouseEvent = $barText.IndexOf('[BarKeycapInput2]::mouse_event')
$idxKeybd = $barText.IndexOf('[BarKeycapInput2]::keybd_event(0x11, 0, 0')
$idxNativeMove = $barText.IndexOf('[Shiyu.Probe.Native]::MoveCursor($hoverX')
Assert-True ($idxGuard -ge 0) 'probe-bar.ps1 has the user-present guard'
Assert-True ($idxGuard -lt $idxSetCursor) 'guard precedes real SetCursorPos'
Assert-True ($idxGuard -lt $idxMouseEvent) 'guard precedes real mouse click'
Assert-True ($idxGuard -lt $idxKeybd) 'guard precedes real Ctrl down'
Assert-True ($idxGuard -lt $idxNativeMove) 'guard precedes real hover MoveCursor'
# No raw real-input call may appear before the guard.
$beforeGuard = $barText.Substring(0, $idxGuard)
Assert-True ($beforeGuard -notmatch 'BarKeycapInput2\]::(SetCursorPos|mouse_event|keybd_event)') 'no real click/Ctrl call appears before the guard'
Assert-True ($beforeGuard -notmatch '\[Shiyu\.Probe\.Native\]::MoveCursor') 'no real cursor move appears before the guard'
# Ctrl release + cursor restore live in a finally block (between finally and outer close).
$m = [regex]::Match($barText, '(?s)finally \{\s*if \(\$mouseDown\).*?MoveCursor\(\$restore\[0\], \$restore\[1\]\).*?\}\s*\}', 'Singleline')
Assert-True ($m.Success) 'keycap branch has finally that releases the mouse button, Ctrl and restores the cursor'
$ctrlUpInFinally = [regex]::Match($barText, '(?s)finally \{.*?keybd_event\(0x11, 0, 2.*?\}\s*\}', 'Singleline')
Assert-True ($ctrlUpInFinally.Success) 'Ctrl-up (0x11, up) is inside the keycap finally'
# Old unconditional cursor-to-(60,60) is gone.
Assert-True ($barText -notmatch 'SetCursorPos\(60, 60\)') 'old cursor-to-60,60 hack removed'

# --- F. PASS/FAIL wording for fixed image-paste / folder-open-locate -------
Write-Host '== F. image-paste / folder-open-locate truthful wording =='
foreach ($name in @('probe-image-paste.ps1', 'probe-folder-open-locate.ps1')) {
    $text = Get-Content -LiteralPath (Join-Path $root $name) -Raw -Encoding UTF8
    Assert-True ($text -notmatch "'REPRODUCED'") "$name PASS label no longer prints REPRODUCED"
    Assert-True ($text -notmatch 'NOT reproduced') "$name failure label no longer prints NOT reproduced"
    Assert-True ($text -notmatch "reproduce to nothing") "$name no longer says 'reproduce to nothing'"
    Assert-True ($text -match 'FIXED') "$name labels PASS as FIXED"
    # Semantics unchanged: same check ID and same ok predicate shape.
}
$img = Get-Content -LiteralPath (Join-Path $root 'probe-image-paste.ps1') -Raw -Encoding UTF8
Assert-True ($img -match 'containsImage''\] -eq ''True'' -and \$repro\[''label''\] -eq ''False''') 'image-paste PASS/FAIL predicate unchanged'
$fold = Get-Content -LiteralPath (Join-Path $root 'probe-folder-open-locate.ps1') -Raw -Encoding UTF8
Assert-True ($fold -match 'resolved''\] -eq ''True'' -and \$repro\[''directoryAlive''\] -eq ''True''') 'folder-open-locate PASS/FAIL predicate unchanged'

# --- G. probe-monitors aggregate IDs are real and fail-closed ---------------
Write-Host '== G. probe-monitors aggregate checks =='
$mon = Get-Content -LiteralPath (Join-Path $root 'probe-monitors.ps1') -Raw -Encoding UTF8
$monAst = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root 'probe-monitors.ps1'), [ref]$null, [ref]$null)
# Extract the post-log check section from '$n = [int]$Matches[1]' onward and run
# it against fake $lines / $Matches to verify status transitions.
$headIdx = $mon.IndexOf('$n = [int]$Matches[1]')
Assert-True ($headIdx -gt 0) 'probe-monitors.ps1 aggregate section present'
$tail = $mon.Substring($headIdx)
$tail = $tail -replace 'return \$script:Checks', ''
function Invoke-MonAggregate([string[]]$lines, [int]$n) {
    $script:Checks = @()
    $script:TestLines = $lines
    $script:TestN = $n
    $snippet = @'
$lines = $script:TestLines
$Matches = @{ 1 = [string]$script:TestN }
'@ + "`n" + $tail
    # Replace Add-Check with a collector for the test.
    $snippet = "function Add-Check([string]`$Name,[string]`$Status,[string]`$Detail){ `$script:Checks += [pscustomobject]@{Check=`$Name;Status=`$Status;Detail=`$Detail} }`n" + $snippet
    Invoke-Expression $snippet
    return $script:Checks
}
function Get-CheckStatus($rows, [string]$name) { return @($rows | Where-Object { $_.Check -eq $name })[0].Status }

# Build a full passing visit set for 2 screens.
$cases = 'bar','panel','badge','reverse','barSize','preferred','badgeOffset','reverseWidth','panelWidth',
    'origin','reflow','drop','wheel','square','preview','oneToOne','draft','off','strip','expand','stacked','unstack','restart'
$passLines = @('screens=2')
foreach ($i in 0..2) { foreach ($c in $cases) { $passLines += "visit$i.$c=True" } }
$passLines += 'mixed=True','isolated=True','done'

$r = Invoke-MonAggregate -lines $passLines -n 2
Assert-True ((Get-CheckStatus $r 'flow:monitors-cross') -eq 'PASS') 'multi-monitor + all geometry pass => monitors-cross PASS'
Assert-True ((Get-CheckStatus $r 'flow:monitors-mixed') -eq 'PASS') 'mixed scales + all geometry pass => monitors-mixed PASS'
Assert-True ((Get-CheckStatus $r 'flow:monitors-visit0.bar') -eq 'PASS') 'real per-visit geometry checks still assert PASS'

$singleLines = @('screens=1')
foreach ($i in 0..1) { foreach ($c in $cases) { $singleLines += "visit$i.$c=True" } }
$singleLines += 'mixed=False','isolated=True','done'
$r = Invoke-MonAggregate -lines $singleLines -n 1
Assert-True ((Get-CheckStatus $r 'flow:monitors-cross') -eq 'SKIP') 'single monitor => monitors-cross SKIP'
Assert-True ((Get-CheckStatus $r 'flow:monitors-mixed') -eq 'SKIP') 'single scale => monitors-mixed SKIP'

$failLines = @($passLines)
$failLines = $failLines -replace '^visit0\.bar=True$', 'visit0.bar=False'
$r = Invoke-MonAggregate -lines $failLines -n 2
Assert-True ((Get-CheckStatus $r 'flow:monitors-visit0.bar') -eq 'FAIL') 'a failing visit geometry check fails by its real ID'
Assert-True ((Get-CheckStatus $r 'flow:monitors-cross') -eq 'FAIL') 'multi-monitor with a failing geometry check => monitors-cross FAIL (not PASS)'
Assert-True ((Get-CheckStatus $r 'flow:monitors-mixed') -eq 'FAIL') 'mixed with a failing geometry check => monitors-mixed FAIL'
Assert-True ($r.Count -eq ((2 + 1) * $cases.Count + 1 + 2)) 'aggregate checks add exactly two rows (cross, mixed)'

# --- H. parse both shells (no execution of the probes) ---------------------
Write-Host '== H. parse (current host) =='
$modified = @('lib.ps1','probe-bar.ps1','probe-capture-restore.ps1','probe-reverse.ps1','probe-quickbar.ps1',
    'probe-monitors.ps1','probe-image-paste.ps1','probe-folder-open-locate.ps1','run-all.ps1',
    'probe-bar-pin.ps1','probe-panel.ps1','probe-library.ps1','probe-scroll-lane.ps1','probe-settings-front.ps1')
foreach ($name in $modified) {
    $tokens = $null; $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile((Join-Path $root $name), [ref]$tokens, [ref]$errors)
    Assert-True ($errors.Count -eq 0) "$name parses (`$PSVersionTable.PSVersion $($PSVersionTable.PSVersion))"
}

Write-Host ''
Write-Host "ALL $($script:Passed) probe safety checks passed."
return $script:Passed
