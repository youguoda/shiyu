# Local fixtures only. No installed app, real package or human sign-off.
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'manual-acceptance.cs'
$root = Join-Path ([IO.Path]::GetTempPath()) ('shiyu-manual-' + [guid]::NewGuid().ToString('N'))
$bin = Join-Path $root 'bin'
$gate = Join-Path $bin 'manual-acceptance.dll'
$records = Join-Path $root 'records'
$script:checks = 0
function Require([bool]$Condition, [string]$Name) {
    if (!$Condition) { throw "FAIL $Name" }
    $script:checks++
    Write-Host "PASS $Name"
}
function Case([string]$Name, [int]$ExitCode, [string]$Expected, [string[]]$Arguments) {
    $output = & dotnet $gate @Arguments
    $code = $LASTEXITCODE
    if ($code -ne $ExitCode -or !(($output -join "`n").Contains($Expected))) {
        throw "${Name}: expected $ExitCode '$Expected', got $code : $output"
    }
    Require $true $Name
}
function Load([string]$Path) {
    $options = @{}
    if ((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')) { $options.DateKind = 'String' }
    Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json @options
}
function Save($Report, [string]$Path) {
    [IO.File]::WriteAllText($Path, ($Report | ConvertTo-Json -Depth 6))
}
function Result([string]$key, [string]$state = 'PASS', [string]$date = $today) {
    [pscustomobject]@{ Status=$state; Day=$date; Ref="fixture-$key"; Observed='synthetic observation' }
}
function Fill($Report) {
    foreach ($i in 1..20) { $Report.Core."R$i" = Result "$($Report.Number)-r$i" }
    $Report.Matrix.($Report.Primary) = Result "$($Report.Number)-primary"
    $Report.Decision = 'ACCEPTED'
}
New-Item -ItemType Directory -Path $records | Out-Null
try {
    if (!(Test-Path -LiteralPath $source)) { throw 'missing manual-acceptance.cs' }
    & dotnet build $source -c Release -o $bin -v:q
    if ($LASTEXITCODE) { throw 'manual checker did not build' }
    $now = Get-Date
    $today = $now.ToString('yyyy-MM-dd')
    $quarter = '{0}-Q{1}' -f $now.Year,[Math]::Ceiling($now.Month / 3.0)
    $a = Join-Path $records 'first.v7.json'
    $b = Join-Path $records 'next.v7.json'
    $zip = Join-Path $root 'fixture one.zip'
    $other = Join-Path $root 'fixture two.zip'
    [IO.File]::WriteAllText($zip, 'synthetic first candidate')
    [IO.File]::WriteAllText($other, 'synthetic second candidate')
    $primary = 'w11-24h2.150.light.ms.100'
    $start = @('init','41','0.18.6-rc1',('a'*40),$zip,$primary,$a)
    $check = @('check',$a,$zip)
    $pair = @('pair',$a,$zip,$b,$other)
    $period = @('quarter',$quarter,$records)
    Case 'new record starts empty' 0 'NOT_RUN' $start
    $blank = [IO.File]::ReadAllText($a)
    Case 'refuse overwriting existing evidence' 2 'INVALID' $start
    Require ($blank -ceq [IO.File]::ReadAllText($a)) 'record unchanged'
    Case 'empty is not pass' 2 'core=0/20' $check
    $cli = & dotnet run --file $source -- check $a $zip
    Require ($LASTEXITCODE -eq 2 -and ($cli -join "`n").Contains('core=0/20')) 'documented dotnet run entry point'
    $report = Load $a
    $cells = @($report.Matrix.PSObject.Properties.Name)
    Require ($cells.Count -eq 72 -and @($cells | Sort-Object -Unique).Count -eq 72) '72 distinct environments'
    Require ($cells -ccontains 'w10-22h2.mixed.dark.sogou.150' -and $cells -ccontains 'w11-23h2.100.light.ms.100') 'matrix endpoints'
    Require (@($report.Core.PSObject.Properties.Name).Count -eq 20) '20 core paths'
    Require ($report.Sha256 -ieq (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash) 'actual artifact hash'
    Require ($report.Decision -ceq 'PENDING' -and !@($report.Matrix.PSObject.Properties | Where-Object { $null -ne $_.Value }).Count -and
        !@($report.Core.PSObject.Properties | Where-Object { $null -ne $_.Value }).Count) 'no prefilled human results'
    Fill $report
    Save $report $a
    $good = [IO.File]::ReadAllText($a)
    Case 'complete one release' 0 'core=20/20 matrix=1/72' $check
    Case 'artifact mismatch' 2 'INVALID' @('check',$a,$other)
    Case 'a release is not a full quarter' 2 'matrix=1/72' $period
    function Change([string]$name, [scriptblock]$mutate, [int]$code=2, [string]$expected='INVALID') {
        [IO.File]::WriteAllText($a, $good)
        $entry = Load $a
        & $mutate $entry
        Save $entry $a
        Case $name $code $expected $check
    }
    Change 'missing core row' {param($r) $r.Core.PSObject.Properties.Remove('R13')}
    Change 'missing environment' {param($r) $r.Matrix.PSObject.Properties.Remove($cells[1])}
    Change 'invalid primary display' {param($r) $r.Primary='w11-24h2.100.light.none.100'}
    Change 'Win10 observation alone cannot qualify a Windows 11 release' {param($r)
        $r.Matrix.($r.Primary)=$null
        $r.Primary='w10-22h2.100.light.ms.100'
        $r.Matrix.($r.Primary)=Result 'unsupported-primary'
    }
    Change 'missing physical scales for mixed displays' {param($r)
        $r.Matrix.'w11-24h2.mixed.dark.ms.100'=Result 'no-displays'
    }
    Change 'two displays at 150 percent are not mixed DPI' {param($r)
        $cell=Result 'same-dpi'
        Add-Member -InputObject $cell -NotePropertyName Displays -NotePropertyValue @(150,150)
        $r.Matrix.'w11-24h2.mixed.dark.ms.100'=$cell
    }
    Change 'a missing second display is a skip, not an invalid record' {param($r)
        $r.Matrix.'w11-24h2.mixed.dark.ms.100'=Result 'one-display' 'SKIP'
    } 2 'mixed.dark.ms.100:SKIP'
    Change 'null core' {param($r) $r.Core=$null}
    Change 'null observation field' {param($r) $r.Core.R1.Observed=$null}
    Change 'unknown record field' {param($r) Add-Member -InputObject $r -NotePropertyName Approved -NotePropertyValue $true}
    Change 'pass without observation' {param($r) $r.Core.R8.Observed=' '}
    Change 'pass without evidence reference' {param($r) $r.Core.R8.Ref=''}
    Change 'placeholder observation' {param($r) $r.Core.R8.Observed='TODO'}
    Change 'placeholder evidence' {param($r) $r.Core.R8.Ref='TBD'}
    Change 'copied evidence identifier' {param($r) $r.Core.R8.Ref=$r.Core.R7.Ref}
    Change 'missing field' {param($r) $r.Core.R1.PSObject.Properties.Remove('Day')}
    Change 'record predates this candidate' {param($r) $r.Core.R8.Day=$now.AddDays(-2).ToString('yyyy-MM-dd')}
    Change 'future evidence' {param($r) $r.Core.R1.Day=$now.AddDays(2).ToString('yyyy-MM-dd')}
    Change 'unexpected success literal' {param($r) $r.Core.R1.Status='ok'}
    Change 'malformed commit' {param($r) $r.Commit='master'}
    Change 'unspecified decision' {param($r) $r.Decision='PENDING'} 2 'PENDING'
    Change 'rejected without explanation' {param($r) $r.Decision='REJECTED'}
    Change 'rejected build' {param($r) $r.Decision='REJECTED'; $r.DecisionNote='stopped at setup'} 1 'REJECTED'
    Change 'not run' {param($r) $r.Core.R4=$null} 2 'R4:NOT_RUN'
    Change 'explicit skip is not pass' {param($r) $r.Core.R11.Status='SKIP'} 2 'R11:SKIP'
    Change 'wrong cell cannot stand in for primary' {param($r) $r.Matrix.($r.Primary)=$null; $r.Matrix.($cells[0])=Result 'other'} 2 'primary=NOT_RUN'
    Change 'fail outranks an unrelated skip' {param($r) $r.Core.R2.Status='SKIP'; $r.Core.R6.Status='FAIL'} 1 'R6:FAIL'
    Change 'other attempted cell still failed' {param($r) $r.Matrix.($cells[0])=Result 'bad' 'FAIL'} 1 'FAIL'
    [IO.File]::WriteAllText($a, $good.Replace('"R1":','"R1":null,"R1":'))
    Case 'duplicate JSON property' 2 'INVALID' $check
    [IO.File]::WriteAllText($a, $good.Substring(0, $good.Length / 2))
    Case 'truncated JSON' 2 'INVALID' $check
    [IO.File]::WriteAllText($a, $good)
    Case 'create next candidate' 0 'NOT_RUN' @('init','42','0.18.6-rc2',('b'*40),$other,$primary,$b)
    $next = Load $b
    Fill $next
    Save $next $b
    Case 'two consecutive distinct candidates' 0 'PAIR' $pair
    $next.Core.R6.Ref=$report.Core.R6.Ref
    Save $next $b
    Case 'old evidence copied into second candidate' 2 'INVALID' $pair
    Fill $next
    $next.Number=43
    Save $next $b
    Case 'gap in candidate numbers' 2 'INVALID' $pair
    $next.Number=42
    $next.Commit=$report.Commit
    Save $next $b
    Case 'rebuild of same commit is not a second candidate' 2 'INVALID' $pair
    $next.Commit='b'*40
    $next.Sha256=$report.Sha256
    Save $next $b
    Case 'relabelled artifact cannot pass twice' 2 'INVALID' @('pair',$a,$zip,$b,$zip)
    $next.Sha256=(Get-FileHash -LiteralPath $other).Hash.ToLowerInvariant()
    $next.Core.R19.Status='FAIL'
    Save $next $b
    Case 'failed second candidate' 1 'R19:FAIL' $pair
    $next.Core.R19.Status='SKIP'
    Save $next $b
    Case 'skipped second candidate' 2 'R19:SKIP' $pair
    $next.Core.R19.Status='PASS'
    $i=0
    foreach ($key in $cells) {
        $i++
        $cell=Result "grid-$i"
        if ($key -like '*.mixed.*') { Add-Member -InputObject $cell -NotePropertyName Displays -NotePropertyValue @(100,150) }
        if ($i % 2) { $report.Matrix.$key=$cell }
        else { $next.Matrix.$key=$cell }
    }
    Save $report $a
    Save $next $b
    Case 'quarter can combine dated environments' 0 'matrix=72/72' $period
    $next.Matrix.($cells[0])=Result 'regression' 'FAIL'
    Save $next $b
    Case 'current failure overrides old pass' 1 'matrix=71/72' $period
    $next.Matrix.($cells[0])=Result 'not-tested' 'SKIP'
    Save $next $b
    Case 'current skip is not covered by old pass' 2 'matrix=71/72' $period
    $next.Matrix.($cells[0])=Result 'retested'
    $next.Core.R6=$null
    Save $next $b
    Case 'unverified candidate cannot complete the period' 2 'UNCONFIRMED' $period
    Fill $next
    Save $next $b
    Case 'other quarter receives no credit' 2 'matrix=0/72' @('quarter','2000-Q1',$records)
    $next.Number=41
    Save $next $b
    Case 'duplicated sequence number' 2 'INVALID' $period
    Case 'invalid quarter' 2 'INVALID' @('quarter','2026-Q5',$records)
    Write-Host "PASS $script:checks manual record checks (synthetic only)"
} finally {
    Remove-Item -LiteralPath $root -Recurse -Force
}
