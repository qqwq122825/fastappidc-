param([switch]$Apply)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
$artifacts = [IO.Path]::GetFullPath((Join-Path $root 'artifacts'))
$keep = 'history-export-win-x64'
$archive = Join-Path $artifacts 'archive'
$reportPath = Join-Path $artifacts 'WORKSPACE_CLEANUP.json'
$records = [Collections.Generic.List[object]]::new()
function Assert-Scoped([string]$Path) {
    $absolute = [IO.Path]::GetFullPath($Path)
    if (-not $absolute.StartsWith($artifacts + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw "Outside artifacts: $absolute" }
    $item = Get-Item -LiteralPath $absolute -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked target refused: $absolute" }
    if ($item.PSIsContainer) {
        $links = Get-ChildItem -LiteralPath $absolute -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }
        if ($links) { throw "Linked child refused: $absolute" }
    }
    return $absolute
}
function Remove-Generated([string]$Path, [string]$Reason) {
    $absolute = Assert-Scoped $Path
    $item = Get-Item -LiteralPath $absolute -Force
    $files = if ($item.PSIsContainer) { @(Get-ChildItem -LiteralPath $absolute -Recurse -File -Force) } else { @($item) }
    $bytes = ($files | Measure-Object -Property Length -Sum).Sum
    $records.Add([pscustomobject]@{path=$absolute;bytes=[long]$bytes;files=$files.Count;reason=$Reason})
    if ($Apply) { Remove-Item -LiteralPath $absolute -Recurse -Force }
}
# Only known generated fixtures/build names, never arbitrary user directories.
$prefix = '^(average-speed-|control-delta-|format-check-|no-blank-|package-smoke-|progress-fixture-|real-timeout-|export-check-|remaining-|speed-file-|sqlite-default-path-|start-flow-|ttl-debug-history-|workspace-data-)'
$exact = @('api-fixture-data','api-portable-fixture-data','categories-web-preview','concurrency-fixture-data','dashboard-fixture-data','data-task-fixture','data-task-web-preview','feature-fixture-data','file-benchmark','file-io-fixture-data','file-web-preview','isolated-package','mock-benchmark','mock-fixture','no-blank-web-preview','progress-web-preview','proxy-pool-ui','random-window','server-ready-fixture-data','single-table-fixture','single-table-web-preview','speed-file-web-preview','stream-performance','test-data','tls-fixture','ttl-debug-web-preview','ui-file-preview','ui-final-preview','ui-native-preview','web-preview')
$targets = @(Get-ChildItem -LiteralPath $artifacts -Directory | Where-Object { $_.Name -ne $keep -and ($_.Name -match $prefix -or $_.Name -in $exact -or $_.Name -match '-win-x64(?:-.*)?$') })
$running = @(Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -and $_.ExecutablePath.StartsWith($artifacts + '\', [StringComparison]::OrdinalIgnoreCase) })
foreach ($directory in $targets) {
    foreach ($process in $running) {
        if ($process.ExecutablePath.StartsWith($directory.FullName + '\', [StringComparison]::OrdinalIgnoreCase)) { throw "Running process $($process.ProcessId) protects $($directory.FullName)" }
    }
    $null = Assert-Scoped $directory.FullName
}
if ($Apply) {
    New-Item -ItemType Directory -Path $archive -Force | Out-Null
    # Consolidate historical evidence, not source or runtime settings. Only small
    # files from generated fixtures enter this archive; huge inputs are reproducible.
    $zip = Join-Path $archive 'historical-evidence.zip'
    if (Test-Path -LiteralPath $zip) { throw "Evidence archive exists; review before rerun: $zip" }
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $stream = [IO.File]::Open($zip,[IO.FileMode]::CreateNew)
    $z = [IO.Compression.ZipArchive]::new($stream,[IO.Compression.ZipArchiveMode]::Create,$false)
    $topKeep = @('NodeController-server-win-x64.zip','TASK_HISTORY_RESULT.json','TASK_HISTORY_COMMANDS.json','HISTORY_STORAGE_DESIGN.txt','FINAL_ROLE_REOPEN.json','history-page-preview.png','WORKSPACE_CLEANUP.json')
    $topFiles = @(Get-ChildItem -LiteralPath $artifacts -File | Where-Object { $_.Name -notin $topKeep })
    $smallEvidence = @($targets | ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -File -Recurse | Where-Object { $_.Length -lt 2097152 -and ($_.Name -match '(RESULT|DATASET|samples|metrics|report)' -or $_.Extension -in '.log','.png') -and $_.FullName -notmatch '\\settings\\|\.sqlite' } })
    try {
        foreach ($file in @($topFiles) + @($smallEvidence)) {
            $name = $file.FullName.Substring($artifacts.Length+1).Replace('\','/')
            $entry = $z.CreateEntry($name,[IO.Compression.CompressionLevel]::Optimal)
            $output = $entry.Open(); $input = [IO.File]::OpenRead($file.FullName)
            try { $input.CopyTo($output) } finally { $input.Dispose(); $output.Dispose() }
        }
    } finally { $z.Dispose(); $stream.Dispose() }
    $check = [IO.Compression.ZipFile]::OpenRead($zip)
    try { if ($check.Entries.Count -ne ($topFiles.Count+$smallEvidence.Count)) { throw 'Archive entry mismatch' };foreach($entry in $check.Entries){$s=$entry.Open();try{$s.CopyTo([IO.Stream]::Null)}finally{$s.Dispose()}} } finally { $check.Dispose() }
    foreach ($file in $topFiles) { Remove-Generated $file.FullName 'Consolidated historical evidence ZIP (reopened)' }
}
foreach ($directory in $targets) {
    # Old release runtime data might contain real settings/history. Preserve it
    # separately rather than treating it as disposable fixture data.
    $data = Join-Path $directory.FullName 'data'
    if ($directory.Name -match '-win-x64(?:-.*)?$' -and (Test-Path -LiteralPath $data)) {
        $destination = Join-Path (Join-Path $archive 'preserved-runtime-data') $directory.Name
        if ($Apply) {
            $null = Assert-Scoped $data
            if (-not ([IO.Path]::GetFullPath($destination)).StartsWith($archive+'\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Bad archive destination' }
            New-Item -ItemType Directory -Path $destination -Force | Out-Null
            Move-Item -LiteralPath $data -Destination (Join-Path $destination 'data')
        }
    }
    Remove-Generated $directory.FullName 'Obsolete build or synthetic test workspace; source generators/reports retained'
}
$transaction = Join-Path $artifacts 'transaction'
Get-ChildItem -LiteralPath $transaction -Directory | Where-Object { $_.Name -match '^(patch-build-|patch-reopen-|task-history-patch-)' } | ForEach-Object { Remove-Generated $_.FullName 'Disposable binary-patch reconstruction workspace' }
Get-ChildItem -LiteralPath $transaction -File | Where-Object { $_.Name -match '^rollback-.*\.(exe|zip|html|cs)$' } | ForEach-Object { Remove-Generated $_.FullName 'Disposable rollback test copy; baseline dependencies preserved' }
$result = [ordered]@{applied=[bool]$Apply;root=$root;keptRelease=(Join-Path $artifacts $keep);keptRuntime='All current release data left untouched; old release data preserved under archive/preserved-runtime-data';removedFiles=($records | Measure-Object files -Sum).Sum;removedBytes=($records | Measure-Object bytes -Sum).Sum;records=$records}
if ($Apply) { [IO.File]::WriteAllText($reportPath,($result | ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false)) }
[pscustomobject]$result | Select-Object applied,keptRelease,removedFiles,removedBytes | ConvertTo-Json
