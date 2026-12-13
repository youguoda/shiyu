# Derive the paths from the projects, never from "the newest directory in bin".
# After an SDK migration the old output may still exist and must not pass checks.
# The app and Core are single-target projects with literal TFMs.
function Get-ShiyuFramework {
    param([Parameter(Mandatory)][ValidateSet('App', 'Core')][string]$Project)
    $path = Join-Path $PSScriptRoot "..\src\Shiyu.$Project\Shiyu.$Project.csproj"
    $xml = New-Object System.Xml.XmlDocument
    $xml.Load($path)
    $targets = $xml.SelectNodes('/Project/PropertyGroup/TargetFramework')
    if ($targets.Count -ne 1 -or $targets[0].InnerText -notmatch '^net\d+\.\d+(-windows[\d.]*)?$') {
        throw "Expected one literal TargetFramework in $path"
    }
    return $targets[0].InnerText
}

function Get-ShiyuAppBin {
    param([Parameter(Mandatory)][ValidateSet('Debug', 'Release')][string]$Configuration)
    $target = Get-ShiyuFramework App
    return [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\src\Shiyu.App\bin\$Configuration\$target"))
}

# Release ignores the environment switches for isolated data and fake input.
# Refuse it before launching a child, including when no metrics were requested.
function Assert-ShiyuProbeExe([string]$Exe) {
    if ([IO.Path]::GetFileName($Exe) -ine 'Shiyu.App.exe' -or !(Test-Path -LiteralPath $Exe -PathType Leaf)) {
        throw "expected a Debug Shiyu.App.exe: $Exe"
    }
    $app = [IO.Path]::ChangeExtension((Get-Item -LiteralPath $Exe).FullName, 'dll')
    if (!(Test-Path -LiteralPath $app -PathType Leaf) -or
        ![Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($app)).Contains('RunProbeCommand')) {
        throw 'probes require the Debug app and its managed assemblies'
    }
}
