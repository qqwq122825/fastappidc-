param([string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\history-controls-win-x64'))
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$env:DOTNET_CLI_HOME = Join-Path $root 'artifacts\cli-home'
$env:NUGET_PACKAGES = Join-Path $root '.nuget\packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$sdk = Join-Path $root '.dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $sdk)) { $sdk = 'dotnet' }
Push-Location $root
try {
    & $sdk build (Join-Path $root 'NodeController.slnx') -c Release
    if ($LASTEXITCODE -ne 0) { throw "Build exit $LASTEXITCODE" }
    & $sdk run --project (Join-Path $root 'tests\Node.Tests\Node.Tests.csproj') -c Release --no-build
    if ($LASTEXITCODE -ne 0) { throw "Tests exit $LASTEXITCODE" }
    & $sdk publish (Join-Path $root 'src\Node.Host\Node.Host.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=false -p:PublishReadyToRun=false -p:DebugType=None -p:DebugSymbols=false -o $OutputDirectory
    if ($LASTEXITCODE -ne 0) { throw "Publish exit $LASTEXITCODE" }
    $file = Join-Path $OutputDirectory 'NodeController.exe'
    $stream = [IO.File]::OpenRead($file); $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-','').ToLowerInvariant() }
    finally { $stream.Dispose(); $sha.Dispose() }
    Write-Output ('EXE=' + [IO.Path]::GetFullPath($file))
    Write-Output ('EXE_SHA256=' + $hash)
} finally { Pop-Location }
