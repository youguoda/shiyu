# Offline fixtures; only marker bytes are needed for this metadata check.
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('shiyu-release-check-' + [guid]::NewGuid().ToString('N'))
$gate = Join-Path $PSScriptRoot 'no-release-probes.ps1'
function Assert-Result([string]$Name, [int]$Expected, [string]$Detail) {
    $output = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $gate -Bin $root
    if ($LASTEXITCODE -ne $Expected -or !(($output -join "`n").Contains($Detail))) {
        throw "$Name expected exit $Expected with $Detail, received $LASTEXITCODE : $output"
    }
    Write-Host "PASS $Name"
}
New-Item -ItemType Directory -Path $root | Out-Null
try {
    $app = Join-Path $root 'Shiyu.App.dll'
    $core = Join-Path $root 'Shiyu.Core.dll'
    $windows = Join-Path $root 'Shiyu.Windows.dll'
    'ProbeClipboard ProbeText' | Set-Content $app -Encoding ASCII
    'ProbeMaxTokens' | Set-Content $core -Encoding ASCII
    'WindowsClipboardImage' | Set-Content $windows -Encoding ASCII
    Assert-Result 'production names within their owners' 0 'clean'
    'ProbePng' | Set-Content $windows -Encoding ASCII
    Assert-Result 'debug PNG hook' 1 'FAILED - 1 probe member(s) in Release: ProbePng'
    'ProbeClipboard' | Set-Content $windows -Encoding ASCII
    Assert-Result 'App exceptions do not apply to Windows' 1 'FAILED - 1 probe member(s) in Release: ProbeClipboard'
    'WindowsClipboardImage' | Set-Content $windows -Encoding ASCII
    'ProbeMaxTokens' | Set-Content $app -Encoding ASCII
    Assert-Result 'Core exceptions do not apply to App' 1 'FAILED - 1 probe member(s) in Release: ProbeMaxTokens'
    'ProbeFileRows' | Set-Content $app -Encoding ASCII
    Assert-Result 'former file lookup exemption removed' 1 'FAILED - 1 probe member(s) in Release: ProbeFileRows'
    'ProbeClipboard' | Set-Content $app -Encoding ASCII
    'ProbeMaxTokens ProbeSample' | Set-Content $core -Encoding ASCII
    Assert-Result 'unknown Core hook' 1 'FAILED - 1 probe member(s) in Release: ProbeSample'
    '' | Set-Content $core -Encoding ASCII
    Assert-Result 'empty input is not a clean assembly' 1 'empty'
    Remove-Item -LiteralPath $core
    Assert-Result 'missing assembly stops the scan' 1 'missing assembly'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force }
