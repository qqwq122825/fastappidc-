param([string]$Executable = (Join-Path $PSScriptRoot '..\NodeController.exe'))
$ErrorActionPreference = 'Stop'
if (-not (Test-Path -LiteralPath $Executable)) {
    $Executable = Join-Path $PSScriptRoot '..\release\NodeController.exe'
}
if (-not (Test-Path -LiteralPath $Executable)) {
    $Executable = Join-Path $PSScriptRoot '..\artifacts\ttl-debug-win-x64\NodeController.exe'
}
if (-not (Test-Path -LiteralPath $Executable)) { throw 'NodeController.exe not found; run Publish.ps1 on build machine first.' }
Start-Process -FilePath $Executable
