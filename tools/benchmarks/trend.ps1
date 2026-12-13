# Read one JSONL history or a directory of *.metrics.jsonl artifacts.
# Exit 0: latest build within budget across its latest 30 attempts per profile.
# Exit 1: failed run/limit.
# Exit 2: absent, malformed, skipped or smoke-only evidence.
param([Parameter(Mandatory)][string]$Path, [string]$Html)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'metrics.ps1')
$culture = [Globalization.CultureInfo]::InvariantCulture
$jsonOptions = @{}
if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) { $jsonOptions.DateKind = 'String' }
function Number([double]$v) { $v.ToString('0.###', $culture) }
function Invalid([string]$why) { Write-Output "INVALID: $why"; exit 2 }

if (!(Test-Path -LiteralPath $Path)) { Invalid 'no input' }
$sources = if (Test-Path -LiteralPath $Path -PathType Container) {
    Get-ChildItem -LiteralPath $Path -Recurse -File -Filter '*.metrics.jsonl'
} else { Get-Item -LiteralPath $Path }
$groups = @{}
$seen = @{}
foreach ($file in $sources) {
    $index = 0
    foreach ($line in [IO.File]::ReadLines($file.FullName)) {
        $index++
        try {
            $r = $line | ConvertFrom-Json @jsonOptions -ErrorAction Stop
            foreach ($name in 'metric','unit','status','build','run','date','environment','render','scenario') {
                if ($r.$name -isnot [string]) { throw 'expected a string' }
            }
            foreach ($name in 'schema','budget','samples') {
                if ($r.$name -isnot [int] -and $r.$name -isnot [long]) { throw 'expected an integer' }
            }
            if ($line.TrimStart() -notlike '{*' -or $r.schema -ne 1 -or $r.metric -cnotin $script:PerfLimits.Keys -or
                $r.build -cnotmatch '^(Debug|Release)-[a-f0-9]{16}$' -or $r.run -cnotmatch '^[a-f0-9]{32}$' -or
                $r.render -cnotin 'default','software' -or $r.environment -cnotmatch '^[a-zA-Z0-9_.-]{1,60}$' -or
                $null -eq $r.PSObject.Properties['value']) { throw 'metadata' }
            $utc = [DateTime]::ParseExact($r.date, 'o', $culture, [Globalization.DateTimeStyles]::RoundtripKind)
            if ($utc.Kind -ne 'Utc') { throw 'UTC required' }
            $missing = if ($r.status -cin 'INCOMPLETE','SKIP') { $r.status } else { '' }
            $actual = New-PerfMetric $r $r.metric $r.scenario $r.value $r.samples $missing
            if ($r.unit -cne $actual.unit -or $r.budget -ne $actual.budget -or $r.status -cne $actual.status) {
                throw 'inconsistent measurement'
            }
            $profile = @($r.metric, $r.build.Split('-')[0], $r.environment, $r.render, $r.scenario) -join '/'
            $identity = "$profile/$($r.run)"
            if ($seen[$identity]) { throw 'duplicate observation' }
            $seen[$identity] = $true
            if (!$groups.ContainsKey($profile)) { $groups[$profile] = New-Object Collections.ArrayList }
            [void]$groups[$profile].Add($actual)
        } catch { Invalid "bad observation in $($file.Name) at line $index" }
    }
    if (!$index) { Invalid 'empty history' }
}
if (!$groups.Count) { Invalid 'no measurements' }

$failed = $false
$partial = $false
$page = New-Object Text.StringBuilder
[void]$page.AppendLine(@'
<!doctype html><html lang="en"><meta charset="utf-8"><title>Shiyu performance</title>
<style>
body{font:16px system-ui;margin:32px auto;padding:0 18px;max-width:960px;color:#183042;background:#f3f6f8}
section{padding:16px 24px;background:white;margin:16px 0;border:1px solid #cad7df;border-radius:10px}
h2{font:600 16px monospace;overflow-wrap:anywhere}svg{width:100%;max-width:880px}
small{display:block;color:#52677a;margin-top:8px}.FAIL,.INCOMPLETE{color:#a32722}.PASS{color:#116954}
</style><h1>Shiyu performance</h1>
<p>Last 30 complete observations per profile, oldest first. Dashed line: budget. Lower is better.
Smoke tests and missing runs are not plotted. Hover a point for the UTC time and build.
Status includes the worst of the latest build's last 30 attempts; a good retry cannot erase a failure.</p>
'@)
foreach ($profile in ($groups.Keys | Sort-Object)) {
    $all = @($groups[$profile] | Sort-Object date,run)
    $latest = $all[-1]
    $full = @($all | Where-Object { $_.status -in 'PASS','FAIL' } | Select-Object -Last 30)
    $attempts = @($all | Where-Object { $_.build -eq $latest.build } | Select-Object -Last 30)
    $values = @($attempts | Where-Object { $_.status -in 'PASS','FAIL' })
    $label = $latest.status
    if ($attempts.status -contains 'INCOMPLETE') { $label = 'INCOMPLETE' }
    elseif ($attempts.status -contains 'FAIL') { $label = 'FAIL' }
    if ($label -in 'SMOKE','SKIP') { $partial = $true }
    if ($label -in 'FAIL','INCOMPLETE') { $failed = $true }
    $css = $label
    $lastValue = 'none'
    if ($full.Count) { $lastValue = Number $full[-1].value }
    $worstValue = 'none'
    if ($values.Count) {
        $worst = ($values | Measure-Object value -Maximum).Maximum
        $worstValue = Number $worst
        if ($worst -gt 1.10 * $latest.budget) { $label += ' RED' }
    }
    $summary = "$label n=$($full.Count) latest=$lastValue $($latest.unit) worst=$worstValue $($latest.unit) budget=$($latest.budget) $($latest.unit)"
    Write-Output "$profile $summary"
    [void]$page.AppendLine("<section><h2>$profile</h2><b class='$css'>$summary</b>")
    [void]$page.AppendLine("<small>Latest run: $($latest.date) / $($latest.build) / $($latest.status) / samples: $($latest.samples)</small>")
    if ($full.Count) {
        $scale = 135.0 / [Math]::Max([double]$latest.budget, [double]($full | Measure-Object value -Maximum).Maximum)
        $budgetY = Number (152 - $scale * $latest.budget)
        $points = @()
        $dots = @()
        for ($i = 0; $i -lt $full.Count; $i++) {
            $r = $full[$i]
            $x = Number (12 + 856.0 * $i / [Math]::Max(1, $full.Count - 1))
            $y = Number (152 - $scale * $r.value)
            $points += "$x,$y"
            $fill = if ($r.status -eq 'PASS') { '#116954' } else { '#b43227' }
            $dots += "<circle cx='$x' cy='$y' r='5' fill='$fill'><title>$($r.date) $($r.build): $(Number $r.value) $($r.unit)</title></circle>"
        }
        [void]$page.AppendLine("<svg viewBox='0 0 880 164'><line x1='0' x2='880' y1='$budgetY' y2='$budgetY' stroke='#aa461c' stroke-dasharray='6 5'/>")
        [void]$page.AppendLine("<polyline points='$($points -join ' ')' fill='none' stroke='#48648a' stroke-width='2'/>$($dots -join '')</svg>")
        [void]$page.AppendLine("<small>Plotted: $($full[0].date) to $($full[-1].date)</small>")
    }
    [void]$page.AppendLine('</section>')
}
if ($Html) { $page.AppendLine('</html>').ToString() | Set-Content -LiteralPath $Html -Encoding UTF8 }
if ($failed) { exit 1 }
if ($partial) { exit 2 }
exit 0
