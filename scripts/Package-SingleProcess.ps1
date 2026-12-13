param([string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\dist'))
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'Run this packaging script on Windows with the .NET 10 SDK installed.'
}
$root = Split-Path $PSScriptRoot -Parent
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$project = Join-Path $root 'samples\OfflineTaskUiHost\OfflineTaskUiHost.csproj'
# Deliverable name = product name (DataVerifier) + single-process version line + platform suffix.
$version = ([xml](Get-Content -LiteralPath $project)).Project.PropertyGroup.Version
if ([string]::IsNullOrWhiteSpace($version)) { throw 'Version is missing from the single-process host project.' }
$deliverable = 'DataVerifier-' + $version + '-win-x64.exe'
$sdk = Join-Path $root '.dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $sdk -PathType Leaf)) {
    $sdk = (Get-Command dotnet -ErrorAction Stop).Source
}
# Publish ONLY the active single-process host; do not build every test/legacy host.
$stage = Join-Path (Join-Path $root 'artifacts') ('.single-process-' + [Guid]::NewGuid().ToString('N'))
$publish = Join-Path $stage 'publish'
$process = $null
Push-Location $root
try {
    New-Item -ItemType Directory -Path $publish -Force | Out-Null
    & $sdk publish $project -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:PublishTrimmed=false `
        -p:PublishReadyToRun=false -p:DebugType=None -p:DebugSymbols=false -o $publish
    if ($LASTEXITCODE -ne 0) { throw "Single-process publish failed: $LASTEXITCODE" }
    $exe = Join-Path $publish 'DataVerifier.exe'
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'DataVerifier.exe is missing.' }

    # Synthetic native UI fixture only: no accounts, authentication or provider APIs.
    # Only the EXE is published to users; this verifies its EXE-only directory.
    $standalone = Join-Path $stage 'standalone'
    New-Item -ItemType Directory -Path $standalone | Out-Null
    $checkExe = Join-Path $standalone 'DataVerifier.exe'
    Copy-Item -LiteralPath $exe -Destination $checkExe
    $stdout = Join-Path $stage 'local-ui.json'
    $stderr = Join-Path $stage 'local-ui.stderr.txt'
    $process = Start-Process -FilePath $checkExe -ArgumentList '--local-ui-check' `
        -WorkingDirectory $standalone -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    $null = $process.Handle
    if (-not $process.WaitForExit(60000)) { throw 'Native local UI fixture timed out.' }
    $process.WaitForExit(); $process.Refresh()
    if ($process.ExitCode -ne 0) {
        $details = Get-Content -LiteralPath $stderr -Raw
        throw "Native local UI fixture failed ($($process.ExitCode)): $details"
    }
    $report = Get-Content -LiteralPath $stdout -Raw | ConvertFrom-Json
    if ($report.firstRows -ne 100 -or $report.queryRows -ne 17 -or $report.resetRows -ne 100 -or -not $report.noPager) {
        throw 'Native bounded-query / no-pagination contract failed.'
    }
    if ($report.displayPollMs -ne 1000 -or -not $report.terminalCategoryCacheRetained) {
        throw 'Native refresh / category-cache contract failed.'
    }

    # Replace the existing deliverable only AFTER publish and local checks succeed.
    New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
    $destination = Join-Path $OutputDirectory $deliverable
    Copy-Item -LiteralPath $exe -Destination $destination -Force
    $hash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $OutputDirectory 'SHA256SUMS.txt'),
        ($hash + '  ' + $deliverable + "`n"), [Text.Encoding]::ASCII)
    Write-Output ('EXE=' + $destination)
    Write-Output ('EXE_SHA256=' + $hash)
    Write-Output 'SINGLE_PROCESS_PACKAGE=PASS'
} finally {
    if ($process -and -not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    Pop-Location
}
