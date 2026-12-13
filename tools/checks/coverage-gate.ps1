# 0 = pass; 1 = below budget; 2 = no trustworthy measurement.
# Core has no per-file exemptions. AppBindings is a separate report and
# measures only the named file, not application-wide coverage.
param(
    [string]$Results = 'TestResults',
    [ValidateRange(0,100)][int]$MinLine = 90,
    [ValidateRange(0,100)][int]$MinFile = 60,
    [string]$Summary,
    [switch]$AppBindings
)
$ErrorActionPreference = 'Stop'
$assembly = if ($AppBindings) { 'Shiyu.App' } else { 'Shiyu.Core' }
if ($AppBindings) { $MinLine = 100; $MinFile = 100 }
function Invalid([string]$message) {
    Write-Output "ERROR coverage: $message"
    exit 2
}

if (!(Test-Path -LiteralPath $Results -PathType Container)) { Invalid 'no coverage report' }
$reports = @(Get-ChildItem -LiteralPath $Results -Recurse -File -Filter 'coverage.cobertura.xml')
if (!$reports.Count) { Invalid 'no coverage report' }
# VSTest also copies the attachment into the TRX run directory. Accept only
# byte-identical copies. Never choose the newest of two different runs.
if ($reports.Count -gt 1) {
    $hashes = @($reports | ForEach-Object { (Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash } |
        Sort-Object -Unique)
    if ($hashes.Count -ne 1) { Invalid 'multiple reports; use a fresh results directory' }
    Write-Output "Identical coverage attachments: $($reports.Count); counting once."
}

$doc = New-Object System.Xml.XmlDocument
$doc.XmlResolver = $null
try { $doc.Load($reports[0].FullName) }
catch { Invalid 'invalid XML' }
$packages = $doc.SelectNodes("/coverage/packages/package[@name='$assembly']")
if ($packages.Count -ne 1) { Invalid "expected exactly one $assembly package" }

# Ignore the method-level mirror of the lines. A partial class can span
# multiple files and generated state machines may share a source line.
$files = @{}
$types = @{}
$bindingPath = $null
foreach ($class in $packages[0].SelectNodes('classes/class')) {
    $path = $class.GetAttribute('filename').Trim().Replace('\','/') -replace '^\./',''
    if (!$path) { Invalid 'missing class filename' }
    if ($path -match '\.(g(\.i)?|generated)\.cs$|(^|/)obj/') { continue }
    if ($AppBindings) {
        if ($path -cnotmatch '(^|/)SettingsBindings\.cs$') { continue }
        if ($bindingPath -and $bindingPath -cne $path) { Invalid 'ambiguous SettingsBindings.cs paths' }
        $bindingPath = $path
        if ($class.SelectSingleNode('lines/line')) { $types[$class.GetAttribute('name')] = $true }
    }
    foreach ($line in $class.SelectNodes('lines/line')) {
        $number = 0
        $hits = 0L
        if (![int]::TryParse($line.GetAttribute('number'), [ref]$number) -or $number -lt 1 -or
            ![long]::TryParse($line.GetAttribute('hits'), [ref]$hits) -or $hits -lt 0) {
            Invalid "invalid line in $path"
        }
        if (!$files.ContainsKey($path)) { $files[$path] = @{} }
        $rows = $files[$path]
        $rows[$number] = $rows[$number] -or $hits -gt 0
    }
}
if ($AppBindings) {
    if (!$bindingPath) { Invalid 'missing SettingsBindings.cs' }
    foreach ($type in 'Shiyu.App.SettingsBindings','Shiyu.App.LanguageOptions') {
        if (!$types[$type]) { Invalid "no executable lines for $type" }
    }
}
if (!$files.Count) { Invalid "no executable $assembly lines" }

$covered = 0L
$total = 0L
$stats = foreach ($path in $files.Keys) {
    $rows = $files[$path]
    $seen = 0
    foreach ($hit in $rows.Values) { if ($hit) { $seen++ } }
    $covered += $seen
    $total += $rows.Count
    [pscustomobject]@{
        file = $path
        covered = $seen
        total = $rows.Count
        percent = 100.0 * $seen / $rows.Count
        passed = (100L * $seen -ge $MinFile * [long]$rows.Count)
    }
}
$sorted = @($stats | Sort-Object percent,file)
$below = @($sorted | Where-Object { !$_.passed })
$overall = 100L * $covered -ge $MinLine * $total
$pass = $overall -and !$below.Count
$scope = if ($AppBindings) { 'Shiyu.App/SettingsBindings.cs' } else { $assembly }
Write-Output ("${scope}: {0}/{1} ({2:N3}%) files={3} minimum={4}% per-file={5}%" -f
    $covered, $total, (100.0 * $covered / $total), $files.Count, $MinLine, $MinFile)
foreach ($row in ($sorted | Select-Object -First 15)) {
    Write-Output ('  {0,7:N3}% {1}/{2} {3}' -f $row.percent,$row.covered,$row.total,$row.file)
}

if ($Summary) {
    [pscustomobject]@{
        assembly = $assembly; covered = $covered; total = $total
        minimum = $MinLine; minimumFile = $MinFile; passed = $pass
        files = $sorted
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $Summary -Encoding UTF8
}
if (!$overall) { Write-Output "FAIL total: $covered/$total < $MinLine%" }
foreach ($row in $below) { Write-Output "FAIL file $($row.file): $($row.covered)/$($row.total) < $MinFile%" }
if (!$pass) { exit 1 }
Write-Output 'PASS coverage'
exit 0
