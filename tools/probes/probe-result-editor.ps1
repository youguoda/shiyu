# Synthetic WPF events, an in-memory model and an in-memory clipboard only.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks

$dir = Join-Path $env:TEMP 'shiyu-probe-run\result-editor'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'result-editor.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'result-editor' -ExtraEnv @{ SHIYU_FAKE_BACKEND = '1'; SHIYU_PROBE_CLIPBOARD = '0' }
try {
    $deadline = (Get-Date).AddSeconds(45)
    while (-not (Test-Path $log) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 250 }
} finally {
    if ($p) { Stop-ProbeApp $p }
}

$lines = if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' }
$cases = [ordered]@{
    local = 'edit and copy without a model; no implicit request'
    selected = 'only the selection reaches the model'
    nested = 'explain a selection from an edited explanation'
    back = 'restore both edited drafts and selections'
    recover = 'revisit a previous answer without a request; cancelling close keeps the draft'
    empty = 'empty model output restores the source'
    stop = 'stop keeps partial text and ignores late output'
    stopLabel = 'a stopped page stays marked after navigating away and back'
    broken = 'a failed stream leaves its partial text editable but marked incomplete'
    switch = 'model or selection changes invalidate the previous destination confirmation'
    dismissTarget = 'Escape cancels a model change without sending or losing the selection'
    scroll = 'returning to a long draft restores its scroll offset and selection'
}
foreach ($step in $cases.Keys) {
    $ok = $lines -contains "$step=True" -and -not ($lines -match '^error=')
    $detail = if ($ok) { $cases[$step] } else { "$($cases[$step]): $($lines -join ', ')" }
    Add-Check "flow:result-editor-$step" $(if ($ok) { 'PASS' } else { 'FAIL' }) $detail
}
return $script:Checks
