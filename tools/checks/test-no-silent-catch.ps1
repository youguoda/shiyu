# Offline fixtures for no-silent-catch.ps1's C# string/char lexer.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools/checks/test-no-silent-catch.ps1
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:TEMP ('shiyu-silent-catch-check-' + [guid]::NewGuid().ToString('N'))
$gate = Join-Path $PSScriptRoot 'no-silent-catch.ps1'

function Invoke-Case([string]$Name, [string]$Source, [int]$Expected) {
    $file = Join-Path $root 'Sample.cs'
    [System.IO.File]::WriteAllText($file, $Source)
    $output = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $gate -SourceRoot $root 2>&1
    $exit = $LASTEXITCODE
    if ($exit -ne $Expected) {
        throw "$Name expected exit $Expected, received $exit : $($output -join "`n")"
    }
    Write-Host "PASS $Name"
}

New-Item -ItemType Directory -Path $root | Out-Null
try {
    $clean = @'
class C {
    void A() {
        try { Work(); }
        catch (Exception ex) {
            var s = $"say: \"{ex.Message}\"";
            Log.Event(s);
        }
    }
}
'@
    Invoke-Case 'escaped quotes do not end a regular string early' $clean 0

    $verbatim = @'
class C {
    void A() {
        try { Work(); }
        catch (Exception ex) {
            var s = @"say ""{0}"" and } still string";
            Log.Event(s);
        }
    }
}
'@
    Invoke-Case 'verbatim quotes do not end a verbatim string early' $verbatim 0

    $hidden = @'
class C {
    void A() {
        try { Work(); }
        catch (Exception ex) {
            var s = $"\"{x}\"";
        }
    }
}
'@
    Invoke-Case 'silent broad catch with escaped quote is still reported' $hidden 1

    $withComment = @'
class C {
    void A() {
        try { Work(); }
        catch (Exception)
        {
            // expected: best effort only
        }
    }
}
'@
    Invoke-Case 'expected comment satisfies the gate' $withComment 0
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
