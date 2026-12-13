# Offline response fixtures only: never load or execute the network probe.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'free-response.ps1')
function Check([string]$name, [bool]$condition) {
    if (!$condition) { throw "FAIL $name" }
    Write-Host "PASS $name"
}
function Read-Fixture([string]$body, [string[]]$lines = @('first'), [int]$code = 200) {
    Read-TencentResult ([pscustomobject]@{ Ok=$true; Body=$body; Status=$code; Ms=75 }) $lines
}
$one = Read-Fixture '{"header":{"ret_code":"succ"},"auto_translation":["one"]}'
Check 'one line' ($one.Ok -and $one.Lines.Count -eq 1 -and $one.Lines[0] -ceq 'one' -and $one.Ms -eq 75)
$multi = Read-Fixture '{"auto_translation":["one","","two"]}' @('first','','second')
Check 'preserved blank line' ($multi.Ok -and $multi.Lines.Count -eq 3 -and $multi.Lines[1] -ceq '')
foreach ($bad in 'null','[{"auto_translation":["one"]}]','{}','not json','{"auto_translation":"one"}',
        '{"auto_translation":[]}','{"auto_translation":[null]}','{"auto_translation":[1]}',
        '{"auto_translation":[" "]}','{"auto_translation":["one","extra"]}',
        '{"header":{"ret_code":null},"auto_translation":["one"]}',
        '{"header":{"ret_code":"private-body"},"auto_translation":["one"]}',
        '{"header":42,"auto_translation":["one"]}') {
    $item = Read-Fixture $bad
    Check "reject malformed response $($bad.Length)" (!$item.Ok -and !$item.Lines -and $item.Detail -and
        !$item.Detail.Contains('private-body') -and $item.Ms -eq 75)
}
Check 'missing line' (!(Read-Fixture '{"auto_translation":["one"]}' @('first','second')).Ok)
Check 'invented text on blank line' (!(Read-Fixture '{"auto_translation":["one","extra"]}' @('first','')).Ok)
Check 'empty line for content' (!(Read-Fixture '{"auto_translation":["one",""]}' @('first','second')).Ok)
foreach ($code in 200,429,503) {
    $busy = Read-Fixture '{"header":{"ret_code":"busy"},"auto_translation":["discard"]}' @('first') $code
    Check "busy status $code stops remaining probes" (!$busy.Ok -and $busy.Busy -and !$busy.Lines)
}
$failure = Read-TencentResult ([pscustomobject]@{ Ok=$false; Ms=8000; Error='before-response-headers' }) @('first')
Check 'timeout stage' (!$failure.Ok -and $failure.Detail.Contains('before-response-headers') -and $failure.Ms -eq 8000)
Check 'skip is not a pass' ((Get-FreeProbeExitCode 0 1 0) -eq 2)
Check 'failure wins over skip' ((Get-FreeProbeExitCode 1 1 1) -eq 1)
Check 'empty set cannot pass' ((Get-FreeProbeExitCode 0 0 0) -eq 2)
Check 'all requested checks passed' ((Get-FreeProbeExitCode 19 0 0) -eq 0)
