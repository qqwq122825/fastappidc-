# Exercise a fresh, packaged preview through normal desktop buttons and a real browser.
# Only this child process is addressed. Run on an isolated Windows CI runner.
[CmdletBinding()]
param([Parameter(Mandatory=$true,Position=0)][string]$Exe,
      [string]$OutputDirectory='browser-evidence')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true') { throw 'Expected an isolated Windows CI runner.' }
$file=Get-Item -LiteralPath $Exe
if ($file.Name -cne 'SingleProcessPreview.exe') { throw 'Expected the packaged preview executable.' }
$edge=@(
  "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
  "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe"
) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (!$edge) { throw 'Microsoft Edge was not found on the runner.' }
if (!(Get-Command node -ErrorAction SilentlyContinue)) { throw 'Node 22 or newer is required.' }
$active=[Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()
if (@($active | Where-Object Port -eq 8776).Length) { throw 'Port 8776 already in use; refusing to target an unrelated listener.' }

Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class PreviewBrowserWindows {
    private delegate bool EnumCB(IntPtr hwnd, IntPtr arg);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumCB callback, IntPtr arg);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr hwnd, EnumCB callback, IntPtr arg);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int max);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, UIntPtr size, StringBuilder text, uint flags, uint limit, out UIntPtr result);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hwnd);
    public static bool Click(int processId, string caption) {
        IntPtr found=IntPtr.Zero;
        EnumWindows(delegate(IntPtr owner, IntPtr arg) {
            uint pid; GetWindowThreadProcessId(owner,out pid);
            if (pid != (uint)processId || !IsWindowVisible(owner)) return true;
            EnumChildWindows(owner,delegate(IntPtr child, IntPtr unused) {
                if (!IsWindowVisible(child) || !IsWindowEnabled(child)) return true;
                var kind = new StringBuilder(256); GetClassName(child,kind,kind.Capacity);
                if (kind.ToString().IndexOf("BUTTON", StringComparison.OrdinalIgnoreCase)<0) return true;
                var text = new StringBuilder(128);
                UIntPtr ignored; SendMessageTimeout(child, 0x0D, (UIntPtr)128, text, 0x02, 400, out ignored);
                if (text.ToString() != caption) return true;
                found=child;return false;
            },IntPtr.Zero);
            return found==IntPtr.Zero;
        },IntPtr.Zero);
        return found!=IntPtr.Zero && PostMessage(found,0xF5,IntPtr.Zero,IntPtr.Zero);
    }
}
'@

$child=Start-Process -FilePath $file.FullName -PassThru
try {
    foreach ($caption in @('网页访问','开启访问')) {
        $clicked=$false
        $deadline=[Diagnostics.Stopwatch]::StartNew()
        while ($deadline.Elapsed.TotalSeconds -lt 25) {
            if ($child.HasExited) { throw "The preview exited while finding the desktop button ($($child.ExitCode))." }
            if ([PreviewBrowserWindows]::Click($child.Id,$caption)) { $clicked=$true;break }
            Start-Sleep -Milliseconds 180
        }
        if (!$clicked) { throw "Desktop button unavailable: $caption" }
    }
    $ready=$false
    $deadline=[Diagnostics.Stopwatch]::StartNew()
    while ($deadline.Elapsed.TotalSeconds -lt 16) {
        if ($child.HasExited) { throw 'The preview exited before the web page opened.' }
        try {
            $auth=Invoke-WebRequest 'http://127.0.0.1:8776/auth' -NoProxy -TimeoutSec 2 -SkipHttpErrorCheck
            if ($auth.StatusCode -in @(200,401,403)) { $ready=$true; break }
        } catch { }
        Start-Sleep -Milliseconds 180
    }
    if (!$ready) { throw 'The packaged EXE did not start the loopback listener in time.' }
    $dest=New-Item $OutputDirectory -ItemType Directory -Force
    node (Join-Path $PSScriptRoot 'Test-BrowserPreview.mjs') $edge $dest.FullName
    if ($LASTEXITCODE -ne 0) { throw 'Browser workflow failed.' }
    if ($child.HasExited) { throw 'The application exited during the browser workflow.' }
} finally {
    if (!$child.HasExited) {
        $null=$child.CloseMainWindow()
        if (!$child.WaitForExit(5000)) { $child.Kill(); $null=$child.WaitForExit(5000) }
    }
    $child.Dispose()
}
