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
