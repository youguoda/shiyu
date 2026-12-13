# Explicit whitelist entry. Never fall back to the system-pointer variant.
param([string]$Exe = '')
$ErrorActionPreference = 'Stop'
$rows = @(& (Join-Path $PSScriptRoot 'probe-preview-workbench.ps1') -Exe $Exe -LocalInput)
$rows
if ($rows.Count -ne 31 -or @($rows | Where-Object Check -eq 'flow:workbench-local').Count -ne 1 -or
    @($rows | Where-Object Check -like 'flow:preview-pin-drag*').Count) {
    throw 'missing local workbench checks or unexpected desktop input mode'
}
