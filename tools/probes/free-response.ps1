# Pure response parsing, shared by the manual probe and offline CI fixtures.
function Read-TencentResult($res, [string[]]$Lines) {
    function Reject([string]$reason, [bool]$busy = $false) {
        [pscustomobject]@{ Ok=$false; Busy=$busy; Detail=$reason; Ms=$res.Ms }
    }
    if (!$res.Ok) { return Reject "request failed: $($res.Error)" }
    if ($res.Status -ne 200) { return Reject "HTTP $($res.Status)" ($res.Status -in 429,503) }
    if (!$res.Body -or !$res.Body.TrimStart().StartsWith('{')) { return Reject 'invalid response envelope' }
    $options = @{}
    if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) { $options.DateKind = 'String' }
    try { $json = ConvertFrom-Json -InputObject $res.Body @options -ErrorAction Stop }
    catch { return Reject 'body is not JSON' }
    if ($json.PSObject.Properties['header']) {
        if ($json.header -isnot [pscustomobject]) { return Reject 'invalid response header' }
        if ($json.header.PSObject.Properties['ret_code']) {
            $code = $json.header.ret_code
            if ($code -isnot [string]) { return Reject 'invalid response status' }
            if ($code -ceq 'busy') { return Reject 'service busy' $true }
            if ($code -cne 'succ') { return Reject 'service refused translation' }
        }
    }
    $out = $json.auto_translation
    if ($out -isnot [array] -or !$out.Count -or $out.Count -ne $Lines.Count) {
        return Reject 'missing or mismatched translation rows'
    }
    for ($i = 0; $i -lt $out.Count; $i++) {
        if ($out[$i] -isnot [string] -or [string]::IsNullOrWhiteSpace($out[$i]) -ne [string]::IsNullOrWhiteSpace($Lines[$i])) {
            return Reject 'invalid translation row or misplaced blank'
        }
    }
    return [pscustomobject]@{ Ok=$true; Busy=$false; Lines=[string[]]$out; Ms=$res.Ms; Detail='' }
}

function Get-FreeProbeExitCode([int]$Passed, [int]$Skipped, [int]$Failed) {
    if ($Failed) { return 1 }
    if ($Skipped -or !$Passed) { return 2 }
    return 0
}
