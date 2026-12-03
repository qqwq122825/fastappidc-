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

# Fresh folder containing ONLY the EXE: prove no sibling SDK/runtime/DLL is needed.
# Isolate all settings so a developer's real API credentials never enter the package.
$scratch = Join-Path (Join-Path $root 'artifacts') ('package-smoke-' + [Guid]::NewGuid().ToString('N'))
$standalone = Join-Path $scratch 'standalone'
New-Item -ItemType Directory -Path $standalone -Force | Out-Null
$copy = Join-Path $standalone 'NodeController.exe'
Copy-Item -LiteralPath $exe -Destination $copy
$stdout = Join-Path $scratch 'stdout.txt'
$stderr = Join-Path $scratch 'stderr.txt'
$variables = @('NODE_HOST_TOKEN','NODE_DATA_DIR','DOTNET_ROOT','DOTNET_MULTILEVEL_LOOKUP')
$saved = @{}
foreach ($name in $variables) { $saved[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
$process = $null
try {
    $env:NODE_HOST_TOKEN = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
    $env:NODE_DATA_DIR = Join-Path $scratch 'isolated-data'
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
    if (-not [IO.File]::Exists($database)) { throw 'SQLite history file was not auto-created.' }
    $dbBytes = [IO.File]::ReadAllBytes($database)
    if ([Text.Encoding]::ASCII.GetString($dbBytes,0,15) -ne 'SQLite format 3') { throw 'SQLite file header invalid.' }
    $health = Request-Local '/health' | ConvertFrom-Json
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
NodeController / Windows x64 / data-only simulation

Close any older native window before double-clicking this EXE. No SDK/runtime installation needed.
Choose/drop one local TXT(original read-only) anywhere on the native form; name,size,header UTF8/BOM and detected account delimiter are displayed. Multiple files/folders/non-TXT are rejected and cannot accidentally start the old input. Native drag/open share the same path; no whole-file copy. Browser upload still4MiB chunks to data/file-cache.
Open/upload completion checks at most64KiB and one nonempty parseable example, with no full scan/count/hash. Click Start validation to stream-read/process. Remaining stays visible as0 before Start; speed is dash. Displayed speed is the cumulative average: classified committed result count divided by this validation elapsed time, including all outcome categories. Before Start dash; completion/cancellation retain the final average. One-second backend telemetry remains available but is not the main speed display.
Fill proxy API, set concurrency(default2000). SOCKS5 is always enabled in both main UIs; no checkbox is displayed. Click Start to save settings, extract original API once, immediately share the fresh first batch across all async worker slots, establish SOCKS5 method negotiation and generate synthetic categories. 1000 entries /2000 slots means2 simultaneous slots per entry; no startup wait for2000 distinctIPs. Each extraction now requests num=1000 (other saved query parameters retained; saved URL unchanged), imports at most1000 entries per request, and never issues1000 separate HTTP requests. Runtime replenisher checks every1s with at most one GET in flight; it fetches only deficits/soon-expiring capacity, not an unlimited pool. TTL defaults60s from request start; expired entries cannot receive new leases; already-started work may finish. SOCKS failures evict/quarantine the entry for60s; configured retries acquire another eligible entry. Empty pool waits for refill/cancel, never direct fallback. Only extraction num is overridden to1000; other query parameters remain as entered. Nondivisible slot allocations differ by at most1; actual entry assignment is stored in existing32B result records via SQLite proxy-ID catalogue for correct paging after restart. No full historical proxy catalogue is held in RAM.
Internal random wait defaults3..5seconds. No delay input boxes or proxy-quality/source selector. One Start entry only.
NO SOCKS CONNECT destination, Google or real account/password checks. Local-only API mode is retained for offline fixtures, not exposed by the main UIs.
Connection retries0..5 and timeout1..60s; failed entries are removed before another entry is selected. Refill retries are paced by the1s single-flight loop; no automatic extra startup extraction.
One result table: while running it shows a bounded latest100 returned-row cache even when ordered disk commit is waiting for an earlier row; after completion/stop it switches back to durable100rows/page. One Export(all selected-category pages), background generation then automatic browser download. History catalogue auto-creates at EXE-directory/data/history.sqlite (NODE_DATA_DIR overrides only for tests); both UIs page task history50at a time and select for viewing/export, not auto-resume. Source TXT must remain available unchanged. WAL/SHM sidecars may appear while SQLite is in use.
Debug is OFF by default: only compact final row classification/statistics, no attempt log. When ON, bounded single writer appends per-attempt stage/outcome/retry decision/entry/duration + mock result and extraction events to attempts.jsonl with seek offsets attempts.idx. Source account/password bytes are not duplicated into SQLite/logs; result source offsets link them. API/password query credentials are never placed in trace logs. There is no real account verification target; HTTP account-server errors cannot be claimed as observed in this simulator.
Seven synthetic account groups: correct/incorrect/not-activated/locked/2FA/not-exists/other; never generate random Timeout. Timeout is reserved for observed TCP/SOCKS5 budget expiration. Connection refusal, negotiation rejection, I/O failure and pool exhaustion are Other with a network reason, never password errors. Failed entries are evicted; configured retries switch to another eligible entry. A successful retry commits only the synthetic final outcome; debug ON retains the real timeout and changed-entry attempt. Legacy history retains its original classifications and labels. This is not a real account login or a measured public exit-IP check.
Startup automatically creates EXE/data/tasks, file-cache and history.sqlite (tests may override NODE_DATA_DIR). Each started task stores job.json, README.txt, rows.bin, category indexes and optional debug logs under data/tasks/YYYY-MM-DD/HH-mm-ss-fff_ID (UTC+8). Old file-cache histories remain readable, not moved. Original TXT is NOT duplicated: previews/exports still require its original unchanged location; missing sources retain statistics only. Backend rejects revalidation of any started/completed/interrupted task ID (409 before provider extraction); select a new TXT for a new task.
Main page contains current task controls (Start/Pause-or-Resume/Terminate), automatic refresh, concurrency and device max-uses(default100), not a history list. Main UIs always enable simulated device pooling; legacy low-level fixtures may explicitly omit it. Each worker first rents an exclusive device; if none is idle it simulates registration1..3s and creates random baseid-ID, then consumes accounts. A worker retains its device across accounts until the use limit, and returns a healthy remainder on EOF/cancel without resetting its lifetime use count. Pause keeps its lease; stop cancels in-flight work before return. Runtime owner-scoped device pool survives task stop, not backend restart. Device registration and account verification are replaceable IDeviceRegistrar/IAccountVerifier modules. The visible result columns are #/Account/Password/Status/DeviceID/Used/HTTP/BusinessCode/WebReview/Reason/TimeoutDetails. Mock HTTP/business codes are explicit simulation (correct200, incorrect401, etc), Web review is NotRun. Per-row device ID and used/limit snapshots live in a version1 12-byte sidecar + SQLite catalogue; bounded optional evidence uses8B offsets and deduplicated JSON templates; new fixed indexes60B/row. original32-byte row and8-byte category indexes remain compatible. Main/history tables show Device ID and usage6/100; no offset/byte-count/proxy column. Registration failures do not fabricate account outcomes. No real device/account endpoint is called. Pause cooperatively stops new dispatch/commits and refill requests; existing connections can finish, and termination works while paused. New-format stopped/interrupted verification tasks resume the saved contiguous committed prefix after restart; already-completed history stays read-only. The original TXT must keep its path/size/mtime; an uncommitted in-flight window can replay. Main and History export buttons request accountPassword format: UTF-8 TXT without BOM, one account----password per CRLF line, no header/status/proxy columns; legacy3-dash delimiters normalize to4, password bytes preserved. Export includes ALL rows of the selected category, not only the current page. Invalid selected rows fail the export with a safe line number; no partial TXT is published. Original-format API remains for compatibility. History Export TXT is in the top toolbar next to View. The top-right History button opens a separate native window/HTML dialog, with choose/View/Delete(confirm)/category/page100/export. Viewing does NOT change current running task. Deleting a running/paused/exporting task is rejected; external original TXT is preserved. History never revalidates. selecting a new TXT returns to current-task mode. Clear data requires administrator+explicit confirmation and an idle file/export workspace; it deletes file-cache and tasks (uploads/indexes/exports/debug) and empties+vacuums the task/proxy database, preserving external source TXT and settings.
Success-account auto-skip is opt-in in native/HTML task settings, default unchecked. Running controls are locked; resume uses the task's saved options.
Web secondary-review seam: structured primary Au="reper" calls IWebReviewVerifier.ReviewAsync through WebReviewCoordinator, within the same bounded worker via an independent Web-page HTTP protocol context (Record/ProxyAddress/Stages/Primary only; no Device/baseid/Device.State). Primary device cooldown starts immediately after primary verification, overlapping Web review; Web never registers/rents/consumes a device and owns its per-call cookie/session independently. The worker may still retain its primary device for the next primary task under the original sticky-lease model. Default implementation performs NO HTTP and reports InterfaceNotConfigured; the row remains TwoFactor, not password-correct/MFA-complete. Reviewed is only an annotation and cannot populate the success-skip index. Implement each future authorized Web request with its own RequestStageRunner budget and honor cancellation; never persist/log credentials/cookies/raw response bodies.
Known unresolved local I/O issues: a slow download can hold the global file-request gate; history deletion does not remove existing export caches/tickets. This is a synthetic test build, not a production-authentication delivery.
Data/settings are plaintext next to EXE; release ZIP contains no real configuration or keys.
TXT<=16GiB,line<=1MiB,mock slots1..8192; legacy indexes40B/row, device+response indexes60B/row plus optional evidence body and device catalogue. Bounded2N queues/reorder. New-format verification has checkpoint resume; parse-only scans and interrupted export generation do not. Upload resumption and Range downloads are separate.
External HTTP/password is opt-in under native Settings, trusted networks only; firewall unchanged.
Windows x64 desktop for GUI, Server Core --serve. Real supplier/remote-server acceptance remains manual.
'@
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'README.txt'), $readme, [Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'SHA256SUMS.txt'), ($hash + '  NodeController.exe' + "`n"), [Text.Encoding]::ASCII)
$zip = Join-Path (Join-Path $root 'artifacts') 'NodeController-server-win-x64.zip'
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
} finally { $create.Dispose(); $zipStream.Dispose() }
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    if ($archive.Entries.Count -ne 3) { throw 'Unexpected ZIP members.' }
    $entry = $archive.GetEntry('NodeController.exe')
    if (-not $entry) { throw 'EXE missing from ZIP.' }
    $stream = $entry.Open(); $sha = [Security.Cryptography.SHA256]::Create()
    try { $zipExeHash = ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-','').ToLowerInvariant() }
    finally { $stream.Dispose(); $sha.Dispose() }
    if ($zipExeHash -ne $hash) { throw 'Packaged EXE hash mismatch.' }
} finally { $archive.Dispose() }
Write-Output ('EXE=' + $exe)
Write-Output ('EXE_SHA256=' + $hash)
Write-Output ('SERVER_ZIP=' + $zip)
Write-Output ('ZIP_SHA256=' + (Get-Sha256 $zip))
Write-Output 'PACKAGE=PASS'
