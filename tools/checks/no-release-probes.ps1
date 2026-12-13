# Probe hooks (members named Probe*) belong to DEBUG builds only: they live in the
# *Probes.cs partials under #if DEBUG. Hooks written straight into a window's main file
# ship in Release - 2026-10-21 found 36 such names, beside a SetCursorPos P/Invoke.
#
# Scan all three assemblies; production names are specific to their owner.
param(
    [string]$Dll = '',
    [string]$Bin = ''
)

$ErrorActionPreference = 'Stop'
if ($Dll -and $Bin) { throw 'choose -Dll or -Bin' }
if (!$Dll -and !$Bin) {
    . (Join-Path $PSScriptRoot '..\build-paths.ps1')
    $Bin = Get-ShiyuAppBin Release
}
$targets = if ($Dll) { $Dll } else {
    foreach ($name in 'Shiyu.App.dll','Shiyu.Windows.dll','Shiyu.Core.dll') { Join-Path $Bin $name }
}
foreach ($path in $targets) {
    Write-Host "no-release-probes: $path"
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        Write-Host 'no-release-probes: FAILED - missing assembly'
        exit 1
    }
    $allowed = switch ([IO.Path]::GetFileName($path)) {
        # DebugOverrides' Release constants only.
        'Shiyu.App.dll' { 'ProbeClipboard','ProbeCommand','ProbeDirectory','ProbeItem','ProbeText' }
        # ConnectionProbe's 16-token cap for the user-facing test connection action.
        'Shiyu.Core.dll' { 'ProbeMaxTokens' }
    }
    $text = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Get-Item -LiteralPath $path).FullName))
    if ([string]::IsNullOrWhiteSpace($text)) {
        Write-Host 'no-release-probes: FAILED - empty assembly'
        exit 1
    }
    $found = [regex]::Matches($text, 'Probe[A-Z][A-Za-z0-9_]*') | ForEach-Object { $_.Value } | Sort-Object -Unique
    $leaked = @($found | Where-Object { $allowed -cnotcontains $_ })
    if ($leaked.Count) {
        Write-Host ("no-release-probes: FAILED - {0} probe member(s) in Release: {1}" -f $leaked.Count, ($leaked -join ', '))
        Write-Host 'Move them into a *Probes.cs partial under #if DEBUG.'
        exit 1
    }
}

Write-Host "no-release-probes: clean"
exit 0
