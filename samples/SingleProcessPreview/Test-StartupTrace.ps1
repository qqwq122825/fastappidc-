# CI smoke test on a fresh GitHub-hosted Windows runner. No network or input data.
# Success exits 0. On failure an error is thrown. Startup evidence has a 35-second
# deadline, followed by at most 5 seconds waiting for the exact launched process.
[CmdletBinding()]
param([Parameter(Mandatory = $true, Position = 0)][Alias('ExePath')][string]$Exe)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true') {
    throw 'Run the startup smoke test on a fresh Windows CI runner.'
}
$file = Get-Item -LiteralPath $Exe
if ($file.PSIsContainer -or $file.Name -cne 'SingleProcessPreview.exe') {
    throw 'Expected the packaged SingleProcessPreview.exe.'
}
function Read-CompleteRows([string]$Path) {
    # FileShare.ReadWrite lets the sampler continue appending while this reader is open.
    # Ignore only a trailing fragment. A malformed, newline-terminated record is an error.
    $fs = [IO.FileStream]::new($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read,
        [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
    try {
        $reader = [IO.StreamReader]::new($fs, [Text.UTF8Encoding]::new($false, $true))
        try { $raw = $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally { $fs.Dispose() }
    $last = $raw.LastIndexOf([char]10)
    if ($last -lt 0) { return }
    foreach ($line in $raw.Substring(0, $last).Split([char]10)) {
        if (![string]::IsNullOrWhiteSpace($line)) {
            ConvertFrom-Json -AsHashtable -InputObject $line
        }
    }
}

function Test-Evidence([object[]]$Rows, [int]$ChildId) {
    if (!$Rows.Length) { return $false }
    $header = $Rows[0]
    if ($header.type -ne 'session_start' -or $header.pid -ne $ChildId -or !$header.session) {
        throw 'The diagnostic file is not the session launched by this check.'
    }
    $shown = $false; $forms = $false; $dashboard = $false; $pulse = $false
    foreach ($r in $Rows) {
        if ($r.session -ne $header.session) { throw 'Mixed trace session.' }
        if ($r.type -ne 'sample') { continue }
        if ($null -ne $r.ui_age_ms -and $r.ui_age_ms -ge 0 -and !$r.ui_stalled) { $pulse = $true }
        foreach ($stage in $r.stages) {
            if ($stage.count -gt 0 -and $stage.total_ms -ge 0) {
                if ($stage.stage -eq 'startup.winforms') { $forms = $true }
                if ($stage.stage -eq 'startup.dashboard') { $dashboard = $true }
            }
        }
        foreach ($m in $r.marks) {
            if ($m.stage -eq 'startup.shown') { $shown = $true }
        }
    }
    return ($shown -and $forms -and $dashboard -and $pulse)
}

# Run against a private copy so a prior run's trace cannot interfere with the test.
$isolated = [IO.Directory]::CreateTempSubdirectory("PreviewStartup-").FullName
try {
    $workdir = [IO.Directory]::CreateDirectory((Join-Path $isolated 'cwd')).FullName
    $bin = [IO.Directory]::CreateDirectory((Join-Path $isolated 'bin')).FullName
    $isolatedExe = Join-Path $bin $file.Name
    [IO.File]::Copy($file.FullName, $isolatedExe, $false)
    $dir = Join-Path (Join-Path $bin $file.BaseName) 'logs/debug'
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $isolatedExe
    $info.WorkingDirectory = $workdir
    $info.UseShellExecute = $false
    $info.ArgumentList.Add('--debug')
    $child = [Diagnostics.Process]::Start($info)
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $path = $null
        $ready = $false
        $liveCount = 0
        do {
            if ($child.HasExited) { throw "Debug EXE exited before startup evidence (code $($child.ExitCode))." }
            if (Test-Path -LiteralPath $dir) {
                $files = @(Get-ChildItem -LiteralPath $dir -Filter 'trace-*.jsonl' -File)
                if ($files.Length -gt 1) { throw 'Unexpected competing trace; aborting the CI check.' }
                if ($files.Length -eq 1) {
                    $path = $files[0].FullName
                    $rows = @(Read-CompleteRows $path)
                    if (Test-Evidence $rows $child.Id) {
                        $liveCount = $rows.Length
                        $ready = $true
                        break
                    }
                }
            }
            Start-Sleep -Milliseconds 200
        } while ($clock.Elapsed.TotalSeconds -lt 35)
        if (!$ready) { throw 'No complete durable startup-stage and UI-heartbeat evidence within 35 seconds.' }

        # No name lookup, process-tree kill or access to another process.
        $child.Kill($false)
        if (!$child.WaitForExit(5000)) { throw 'The test process did not exit in 5 seconds.' }
        $after = @(Read-CompleteRows $path)
        if ($after.Length -lt $liveCount -or !(Test-Evidence $after $child.Id)) {
            throw 'Startup evidence did not survive force-closing the test process.'
        }
        Write-Output "debug_startup_ok=1 debug_startup_force_close_ok=1 debug_startup_records=$($after.Length)"
    } finally {
        try {
            if (!$child.HasExited) {
                $child.Kill($false)
                if (!$child.WaitForExit(5000)) { throw 'Could not clean up the test process in 5 seconds.' }
            }
        } finally { $child.Dispose() }
    }
} finally {
    [IO.Directory]::Delete($isolated, $true)
}

exit 0
