# Isolated location settings and restart recovery. No real library, OS picker or restart.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$invalid = [ordered]@{
    truncated = '{"DataDirectoryOverride":'
    nullLocation = '{"DataDirectoryOverride":null}'
    invalidRule = '{"ExclusionRules":[{"Kind":99,"Value":"fixture"}]}'
    nullRule = '{"ExclusionRules":[null]}'
    nullActions = '{"BarActions":null}'
    duplicate = '{"ExclusionRules":[{"Kind":0,"Value":"fixture"}],"ExclusionRules":[]}'
}
foreach ($case in $invalid.Keys) {
    # Never use the real preferences. If startup incorrectly gets as far as
    # cold-start, the empty seed will reject the measurement and exit.
    $root = Join-Path $env:TEMP ('shiyu-probe-run\bad-settings-' + [guid]::NewGuid().ToString('N'))
    $null = [IO.Directory]::CreateDirectory($root)
    $config = Join-Path $root 'settings.json'
    [IO.File]::WriteAllText($config, $invalid[$case])
    $digest = (Get-FileHash -LiteralPath $config).Hash
    $child = Start-ProbeApp -Exe $Exe -DataDir $root -Cmd 'cold-start' -ExtraEnv @{
        SHIYU_FAKE_BACKEND = '1'
        SHIYU_PROBE_CLIPBOARD = '0'
    }
    try {
        $stopped = $child.WaitForExit(15000) -and $child.ExitCode -eq 1
        $intact = (Test-Path -LiteralPath $config -PathType Leaf) -and
            (Get-FileHash -LiteralPath $config).Hash -ceq $digest
        $onlyConfig = @(Get-ChildItem -LiteralPath $root -Force).Count -eq 1
        $ok = $stopped -and $intact -and $onlyConfig
        Add-Check "flow:location-block-$case" $(if ($ok) { 'PASS' } else { 'FAIL' }) `
            "blocked=$stopped original=$intact onlySettings=$onlyConfig"
    } finally {
        Stop-ProbeApp $child
        Remove-Item -LiteralPath $root -Recurse -Force
    }
}
$dir = Join-Path $env:TEMP 'shiyu-probe-run\location'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'location.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'location' -ExtraEnv @{
    SHIYU_FAKE_BACKEND = '1'
    SHIYU_PROBE_CLIPBOARD = '0'
}
try {
    $deadline = (Get-Date).AddSeconds(60)
    while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 250
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}
$lines = @(if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' })
if ($lines[-1] -ne 'done' -or ($lines -match '^error=')) {
    Add-Check 'flow:location-run' 'FAIL' ("incomplete: " + ($lines -join ', '))
}
foreach ($step in 'refresh','current','invalid','cloud','draft','fit','cancel','nonempty',
    'stale','writeFailure','pending','source','revert','undo','identity','blocked','actions',
    'exit','replaced','previousLocked','previous','stillOffline','reconnected','reopened','isolated',
    'parallel','themeFailure','openFailure') {
    $ok = ($lines -contains "$step=True") -and @($lines -match "^$step=").Count -eq 1
    Add-Check "flow:location-$step" $(if ($ok) { 'PASS' } else { 'FAIL' }) "data location: $step"
}
return $script:Checks
