# Real window actions against in-memory paste and clipboard ports only.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\paste-delivery'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'paste-delivery.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'paste-delivery' -ExtraEnv @{
    SHIYU_FAKE_BACKEND = '1'
    SHIYU_PROBE_CLIPBOARD = '0'
}
try {
    $deadline = (Get-Date).AddSeconds(50)
    while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 250
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}
$lines = @(if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' })
$cases = [ordered]@{
    invalid = 'self, closed and missing windows are rejected'
    rich = 'rich content and one successful paste signal'
    plain = 'plain paste removes both markup formats'
    changed = 'focus moved during image write: copy only'
    elevated = 'higher privilege: copy only, count one use'
    busy = 'clipboard busy: no usage or success signal'
    missingImage = 'expired original never writes a descriptive label'
    unpinned = 'hidden bar with no target offers manual paste'
    batch = 'manual fallback keeps order and skips image usage'
    batchRetry = 'verified batch sends once and counts only included items'
    reverse = 'new copy while waiting on Enter wins'
    retry = 'explicit retry copies to an unknown target without scheduling restore'
    panelNewer = 'automatic translation copy respects a newer copy and cannot claim a refused save'
    duplicate = 'manual save reports an existing result without claiming it added another entry'
    panelCopy = 'automatic translation copy still works when the clipboard is unchanged'
    partialPanel = 'incomplete translation stays visible but is not automatically copied, stored or logged'
    partialManual = 'only an explicit copy takes the complete prefix of an interrupted translation'
    completePanel = 'a successful panel retry copies, saves and logs the complete text with its note once'
    partialReverse = 'incomplete reverse output clears pending Enter without delivery'
    completeReverse = 'explicit reverse retry keeps the note in the in-memory delivery'
}
foreach ($key in $cases.Keys) {
    $ok = $lines -contains "$key=True" -and -not ($lines -match '^error=')
    Add-Check "flow:delivery-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) `
        $(if ($ok) { $cases[$key] } else { $lines -join ', ' })
}
return $script:Checks
