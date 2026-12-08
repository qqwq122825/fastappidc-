param([string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\web-protocol-win-x64'))
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
function Get-Sha256([string]$Path) {
    $stream = [IO.File]::OpenRead($Path); $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-','').ToLowerInvariant() }
    finally { $stream.Dispose(); $sha.Dispose() }
}
& (Join-Path $PSScriptRoot 'Publish.ps1') -OutputDirectory $OutputDirectory
if ($LASTEXITCODE -ne 0) { throw "Publish failed: $LASTEXITCODE" }
$exe = Join-Path $OutputDirectory 'NodeController.exe'
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Published EXE is missing.' }
$hash = Get-Sha256 $exe
$versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
$releaseVersion = $versionInfo.FileVersion
$productVersion = $versionInfo.ProductVersion
if ($productVersion -notmatch '\+([0-9a-fA-F]{7})') { throw 'Missing real source revision in EXE ProductVersion.' }
$releaseCommit = $Matches[1].ToLowerInvariant()
$packageName = "NodeController-v$releaseVersion-$releaseCommit-win-x64"

# Fresh folder containing ONLY the EXE: prove no sibling SDK/runtime/DLL is needed.
# Isolate all settings so a developer's real API credentials never enter the package.
$scratch = Join-Path (Join-Path $root 'artifacts') ('package-smoke-' + [Guid]::NewGuid().ToString('N'))
$standalone = Join-Path $scratch 'standalone'
New-Item -ItemType Directory -Path $standalone -Force | Out-Null
$copy = Join-Path $standalone 'NodeController.exe'
Copy-Item -LiteralPath $exe -Destination $copy
$stdout = Join-Path $scratch 'stdout.txt'
$stderr = Join-Path $scratch 'stderr.txt'
$variables = @('NODE_HOST_TOKEN','NODE_SETTINGS_DIR','NODE_DATA_DIR','DOTNET_ROOT','DOTNET_MULTILEVEL_LOOKUP')
$saved = @{}
foreach ($name in $variables) { $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
$process = $null
try {
    $env:NODE_HOST_TOKEN = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
    $env:NODE_DATA_DIR = Join-Path $scratch 'isolated-data'
    $env:NODE_SETTINGS_DIR = Join-Path $scratch 'isolated-settings'
    $env:DOTNET_ROOT = Join-Path $scratch 'runtime-not-installed'
    $env:DOTNET_MULTILEVEL_LOOKUP = '0'
    $process = Start-Process -FilePath $copy -ArgumentList '--serve' -WorkingDirectory $standalone -WindowStyle Hidden -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    # Windows PowerShell 5.1 needs a cached handle to retain a real exit code.
    $null = $process.Handle
    $ready = $null
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($process.HasExited) { throw "Standalone EXE exited before READY; inspect $stderr" }
        if (Test-Path -LiteralPath $stdout) {
            $line = Get-Content -LiteralPath $stdout | Where-Object { $_.StartsWith('READY ') } | Select-Object -First 1
            if ($line) { $ready = $line.Substring(6) | ConvertFrom-Json; break }
        }
        Start-Sleep -Milliseconds 100
    }
    if (-not $ready) { throw "Standalone startup timeout; inspect $stderr" }
    function Request-Local([string]$Path, [string]$Method = 'GET', [string]$Body = '') {
        $request = [Net.HttpWebRequest]::Create($ready.url + $Path)
        $request.Proxy = $null; $request.Method = $Method; $request.Timeout = 10000
        $request.Headers.Add('X-Node-Token', $env:NODE_HOST_TOKEN)
        if ($Body) {
            $bytes = [Text.Encoding]::UTF8.GetBytes($Body)
            $request.ContentType = 'application/json'; $request.ContentLength = $bytes.Length
            $stream = $request.GetRequestStream(); $stream.Write($bytes,0,$bytes.Length); $stream.Dispose()
        }
        $response = $request.GetResponse()
        try {
            $reader = New-Object IO.StreamReader($response.GetResponseStream())
            try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
        } finally { $response.Dispose() }
    }
    $database = Join-Path $env:NODE_DATA_DIR 'history.sqlite'
    if ([IO.File]::Exists($database)) { throw 'Legacy history.sqlite must not be recreated.' }
    if (-not [IO.Directory]::Exists((Join-Path $env:NODE_DATA_DIR 'tasks'))) { throw 'Task result directory is missing.' }
    $current = Request-Local '/files/current'
    if (-not [string]::IsNullOrWhiteSpace($current)) { throw 'A fresh process must not adopt a historical task.' }
    $health = Request-Local '/health' | ConvertFrom-Json
    if ($health.version -ne $releaseVersion -or $health.commitId -ne $releaseCommit -or $health.buildId -notlike "*v$releaseVersion*") { throw 'PE/runtime build identity mismatch.' }
    $releaseDate = $health.buildDate.Replace('-', '')
    $packageName = "NodeController-v$releaseVersion-$releaseDate-$releaseCommit-win-x64"
    Write-Output ('BUILD_ID=' + $health.buildId)
    if ($health.pid -ne $process.Id) { throw 'Standalone health PID mismatch.' }
    $html = Request-Local '/'
    if ($html -notmatch 'id="sourceUrl" type="text"') { throw 'Embedded plaintext API UI is missing.' }
    if ($html -notmatch 'id="resultTable"') { throw 'Data-file controls are missing.' }
    if ($html -notmatch 'id="dashboardSummary"') { throw 'Embedded dashboard UI is missing.' }
    $settings = Request-Local '/proxy-api/settings' | ConvertFrom-Json
    if ($settings.sourceUrl -ne '') { throw 'Isolated package unexpectedly contains saved credentials.' }
    $null = Request-Local '/shutdown' 'POST' '{}'
    if (-not $process.WaitForExit(10000)) { throw 'Standalone shutdown timed out.' }
    $process.WaitForExit(); $process.Refresh()
    if ($process.ExitCode -ne 0) { throw "Standalone exit: $($process.ExitCode)" }
    Write-Output 'STANDALONE_SMOKE=PASS (EXE-only fresh directory, unavailable DOTNET_ROOT, health + embedded HTML + graceful shutdown)'
} finally {
    if ($process -and -not $process.HasExited) { $process.Kill(); $process.WaitForExit() }
    foreach ($name in $variables) { [Environment]::SetEnvironmentVariable($name, $saved[$name], 'Process') }
}

$readme = @'
NodeController / Windows x64 / .NET 10 self-contained EXE

Close the old EXE before upgrade. Keep the existing data directory.
The native top bar can check GitHub Releases and upgrade in place. It verifies SHA256SUMS.txt, waits until tasks are idle, replaces only NodeController.exe, preserves data/settings, then restarts. Controller-issued updates use the same wait-for-idle path and never force-stop a task.
Default Windows settings: C:\NodeController\settings (shared across EXE versions/directories; save all task parameters; source start row is remembered). Database and task/error logs stay under this EXE directory/data.
Local/remote use ONE port (default8776). External OFF binds127.0.0.1 only; ON binds all interfaces on the same port, retaining authentication and local-admin isolation. No firewall change.
Both native and browser tables preview at most100 rows. Use the exact full-email query button for other records; preview is not all records in memory. Export remains complete.
New task business records are stored in data/tasks/.../results.sqlite (including plaintext account/password, result, stage0=init/1=complete, HTTP/EC/HSC/AU and timing/counters).
The launcher creates data/闪退恢复-选择任务导出全部分类.bat. After an unexpected exit, close every NodeController process, run that BAT, choose a task number, and retrieve the all-category ZIP from data/recovery-exports. It reads only committed SQLite rows and does not require the original TXT.
Software failures are recorded in errors.txt even when Debug is OFF. Entries contain task/physical-line/stage, classification, exception chain/system codes and sanitized raw error (max2048 characters). Pure timeouts use counters; explicit business rejections are not software exceptions.
Debug adds per-attempt device/proxy/timing traces and safe SPD classification facts, never session keys, decrypted SPD or authentication secrets.
Web/IDMSA secondary review has been removed. Only GSA/SPD primary classification remains.
Default exports still contain account----password only; the new business-detail TXT export includes stage and basic response fields. Both work from new SQLite tasks without the original TXT. Legacy histories and byte-exact original-format exports still require the original file. Binary indexes are retained as compatibility accelerators.
Do not share results.sqlite, account files, device material, settings or business-detail exports: they contain secrets. For troubleshooting share errors.txt and existing run.txt/task-diagnostics.json only, after checking for personal information.
The package contains no real accounts, device identities, saved settings or runtime data. Automated acceptance uses synthetic/loopback fixtures only; real Apple/provider acceptance is not claimed.
Run --serve for the embedded HTTP server; GUI requires Windows desktop. Restrict remote access to trusted networks.
'@
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'README.txt'), ($readme + "`nVersion: $releaseVersion`nCommit: $releaseCommit`nProductVersion: $productVersion`n"), [Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'SHA256SUMS.txt'), ($hash + '  NodeController.exe' + "`n"), [Text.Encoding]::ASCII)
$zip = Join-Path (Join-Path $root 'artifacts') ($packageName + '.zip')
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zipStream = [IO.File]::Open($zip, [IO.FileMode]::Create, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
$create = [IO.Compression.ZipArchive]::new($zipStream, [IO.Compression.ZipArchiveMode]::Create, $false)
try {
    foreach ($file in @($exe, (Join-Path $OutputDirectory 'README.txt'), (Join-Path $OutputDirectory 'SHA256SUMS.txt'))) {
        $entry = $create.CreateEntry([IO.Path]::GetFileName($file), [IO.Compression.CompressionLevel]::Optimal)
        $output = $entry.Open(); $inputFile = [IO.File]::OpenRead($file)
        try { $inputFile.CopyTo($output) } finally { $inputFile.Dispose(); $output.Dispose() }
    }
    $batch = Join-Path $root 'src\Node.Host\RecoveryExport.bat'
    $entry = $create.CreateEntry('data/闪退恢复-选择任务导出全部分类.bat', [IO.Compression.CompressionLevel]::Optimal)
    $output = $entry.Open(); $inputFile = [IO.File]::OpenRead($batch)
    try { $inputFile.CopyTo($output) } finally { $inputFile.Dispose(); $output.Dispose() }
} finally { $create.Dispose(); $zipStream.Dispose() }
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    if ($archive.Entries.Count -ne 4) { throw 'Unexpected ZIP members.' }
    $entry = $archive.GetEntry('NodeController.exe')
    if (-not $entry) { throw 'EXE missing from ZIP.' }
    if (-not $archive.GetEntry('data/闪退恢复-选择任务导出全部分类.bat')) { throw 'Recovery BAT missing from ZIP data directory.' }
    $stream = $entry.Open(); $sha = [Security.Cryptography.SHA256]::Create()
    try { $zipExeHash = ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-','').ToLowerInvariant() }
    finally { $stream.Dispose(); $sha.Dispose() }
    if ($zipExeHash -ne $hash) { throw 'Packaged EXE hash mismatch.' }
} finally { $archive.Dispose() }
Write-Output ('EXE=' + $exe)
Write-Output ('EXE_SHA256=' + $hash)
Write-Output ('SERVER_ZIP=' + $zip)
Write-Output ('ZIP_SHA256=' + (Get-Sha256 $zip))
if ($env:GITHUB_OUTPUT) {
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value ('package_name=' + $packageName)
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value ('package_path=' + $zip)
}
Write-Output 'PACKAGE=PASS'
