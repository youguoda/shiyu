# Run on Windows PowerShell 5.1. All inputs live under one disposable directory.
$ErrorActionPreference = 'Stop'
$gate = Join-Path $PSScriptRoot 'coverage-gate.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('shiyu-gate-' + [guid]::NewGuid().ToString('N'))
$folder = Join-Path $root 'run'
$report = Join-Path $folder 'coverage.cobertura.xml'

function ClassXml([string]$path, [int]$total, [int]$covered) {
    $lines = for ($i = 1; $i -le $total; $i++) {
        '<line number="{0}" hits="{1}" />' -f $i, [int]($i -le $covered)
    }
    return '<class filename="' + $path + '"><lines>' + ($lines -join '') + '</lines></class>'
}

function Case([string]$name, [string]$classes, [int]$exit, [string[]]$fragments, [string]$package='Shiyu.Core', [switch]$AppBindings) {
    if ($classes) {
        $xml = '<coverage line-rate="1"><packages><package name="' + $package + '"><classes>' +
            $classes + '</classes></package></packages></coverage>'
        [IO.File]::WriteAllText($report, $xml)
    }
    $scope = @()
    if ($AppBindings) { $scope = @('-AppBindings') }
    $output = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $gate -Results $root -MinLine 90 -MinFile 60 @scope
    $code = $LASTEXITCODE
    $text = $output -join "`n"
    if ($code -ne $exit) { throw "${name}: exit $code, expected $exit`n$text" }
    foreach ($fragment in $fragments) {
        if (!$text.Contains($fragment)) { throw "${name}: missing $fragment`n$text" }
    }
    Write-Host "PASS $name"
}

New-Item -ItemType Directory -Path $folder | Out-Null
try {
    Case 'missing report' '' 2 'no coverage report'
    Case 'wrong assembly' (ClassXml 'Wrong.cs' 100 100) 2 'Shiyu.Core' 'Shiyu.Windows'
    Case 'empty assembly' '<class filename="Empty.cs"><lines /></class>' 2 'no executable'
    Case 'invalid count' '<class filename="A.cs"><lines><line number="1" hits="bad"/></lines></class>' 2 'invalid line'
    Case 'negative count' '<class filename="A.cs"><lines><line number="1" hits="-1"/></lines></class>' 2 'invalid line'
    Case 'missing path' (ClassXml '' 1 1) 2 'filename'
    Case 'generated only' (ClassXml 'RegexGenerator.g.cs' 10 0) 2 'no executable'
    Case 'exact total and file thresholds' ((ClassXml 'A.cs' 5 3) + (ClassXml 'B.cs' 15 15)) 0 @('18/20', 'A.cs', 'PASS')
    Case 'total too low' (ClassXml 'A.cs' 10 8) 1 @('8/10','FAIL total')
    Case 'one poorly covered file' ((ClassXml 'Good.cs' 90 90) + (ClassXml 'Bad.cs' 10 5)) 1 @('95/100','FAIL file Bad.cs')
    Case 'same line once, any hit counts' ((ClassXml 'src\A.cs' 10 1) + (ClassXml 'src/A.cs' 10 9)) 0 @('9/10','files=1')
    Case 'same basename, different directories' ((ClassXml 'X/A.cs' 1 0) + (ClassXml 'Y/A.cs' 9 9)) 1 @('9/10','files=2','FAIL file X/A.cs')
    Case 'method mirrors do not inflate' '<class filename="A.cs"><methods><method><lines><line number="1" hits="1"/></lines></method></methods><lines><line number="1" hits="0"/></lines></class>' 1 '0/1'
    Case 'generated ignored, hand-written code stays' ((ClassXml 'Made.g.i.cs' 150 0) + (ClassXml 'Real.cs' 10 9)) 0 '9/10'
    Case 'percentage is not rounded up' (ClassXml 'A.cs' 10001 9000) 1 'FAIL total'
    $binding = (ClassXml 'SettingsBindings.cs' 5 5).Replace('<class ', '<class name="Shiyu.App.SettingsBindings" ')
    $language = '<class name="Shiyu.App.LanguageOptions" filename="SettingsBindings.cs"><lines><line number="6" hits="1"/></lines></class>'
    Case 'App file not Core' ($binding + $language) 2 'Shiyu.App' -AppBindings
    Case 'missing binding file' (ClassXml 'Unrelated.cs' 4 4) 2 'SettingsBindings.cs' 'Shiyu.App' -AppBindings
    Case 'missing language class' $binding 2 'LanguageOptions' 'Shiyu.App' -AppBindings
    Case 'missing binding class' $language 2 'Shiyu.App.SettingsBindings' 'Shiyu.App' -AppBindings
    Case 'other code does not count for binding coverage' ($binding + $language + (ClassXml 'Other.cs' 30 0)) 0 @('6/6','minimum=100%') 'Shiyu.App' -AppBindings
    Case 'one missing language line fails' ($binding + $language.Replace('hits="1"', 'hits="0"')) 1 '5/6' 'Shiyu.App' -AppBindings
    Case 'different file with the same basename cannot donate a hit' ($binding + $language.Replace('hits="1"', 'hits="0"') +
        (ClassXml 'Other/SettingsBindings.cs' 6 6)) 2 'ambiguous' 'Shiyu.App' -AppBindings
    [IO.File]::WriteAllText($report, '<coverage>')
    Case 'truncated XML' '' 2 'invalid XML'
    Case 'one valid report' (ClassXml 'A.cs' 5 5) 0 '5/5'
    $copy = Join-Path $root 'coverage.cobertura.xml'
    Copy-Item -LiteralPath $report -Destination $copy
    Case 'TRX duplicates an identical attachment' '' 0 @('5/5','files=1')
    Case 'different reports are refused' (ClassXml 'A.cs' 5 4) 2 'multiple reports'
}
finally { Remove-Item -LiteralPath $root -Recurse -Force }
