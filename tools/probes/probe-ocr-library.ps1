# Actual Windows OCR on 250 synthetic PNGs. No clipboard or network access.
param([string]$Exe = '')
. (Join-Path $PSScriptRoot 'lib.ps1')
if ($Exe -eq '') { $Exe = Get-DefaultProbeExe }
Reset-Checks
$dir = Join-Path $env:TEMP 'shiyu-probe-run\ocr-library'
& (Join-Path $PSScriptRoot 'seed.ps1') -DataDir $dir -AppBin (Split-Path -Parent $Exe) | Out-Null
$log = Join-Path $dir 'ocr-library.log'
Remove-Item $log -ErrorAction SilentlyContinue
$p = Start-ProbeApp -Exe $Exe -DataDir $dir -Cmd 'ocr-library' -ExtraEnv @{ SHIYU_FAKE_BACKEND = '1' }
try {
    $deadline = (Get-Date).AddSeconds(150)
    while (-not (Test-Path $log) -and -not $p.HasExited -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 250
    }
} finally {
    if ($p) { Stop-ProbeApp $p }
}
$lines = @(if (Test-Path $log) { Get-Content $log -Encoding UTF8 } else { 'no log' })
if ($lines -contains 'available=False') {
    Add-Check 'flow:ocr-library' 'SKIP' 'no Windows OCR language available'
} else {
    foreach ($key in 'queue', 'read', 'cached', 'language', 'search', 'missing', 'empty') {
        $ok = $lines -contains "$key=True" -and -not ($lines -match '^error=')
        Add-Check "flow:ocr-library-$key" $(if ($ok) { 'PASS' } else { 'FAIL' }) ($lines -join ', ')
    }
}
return $script:Checks
