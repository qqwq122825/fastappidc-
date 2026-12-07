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
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect { public int Left,Top,Right,Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd,out Rect rect);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hwnd,out Rect rect);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd,IntPtr hdc,uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd,uint flag);
    [DllImport("user32.dll",EntryPoint="GetWindowLongW")] private static extern int WindowStyle(IntPtr hwnd,int index);
    public static IntPtr FindButton(int processId, string caption) {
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
        return found;
    }
    public static bool ClickButton(IntPtr hwnd) {
        return hwnd!=IntPtr.Zero && PostMessage(hwnd,0xF5,IntPtr.Zero,IntPtr.Zero);
    }
    public static IntPtr OwnerForm(IntPtr button) { return GetAncestor(button,2); }

    // A ContextMenuStrip is its own top-level popup. Its items are drawn by the
    // strip, so they cannot be clicked by searching the form's native buttons.
    // Limit input to a visible popup of this EXE anchored at the settings button.
    public static IntPtr FindSettingsMenu(int processId,IntPtr button) {
        Rect anchor;
        if (!GetWindowRect(button,out anchor)) return IntPtr.Zero;
        IntPtr result=IntPtr.Zero;
        EnumWindows(delegate(IntPtr window, IntPtr unused) {
            uint pid; GetWindowThreadProcessId(window,out pid);
            if (pid!=(uint)processId || window==OwnerForm(button) || !IsWindowVisible(window) ||
                (unchecked((uint)WindowStyle(window,-16)) & 0x80000000u)==0) return true;
            var name=new StringBuilder(256); GetClassName(window,name,name.Capacity);
            if (!name.ToString().StartsWith("WindowsForms",StringComparison.OrdinalIgnoreCase)) return true;
            Rect r;
            if (!GetWindowRect(window,out r) || r.Bottom-r.Top<20 ||
                r.Left>anchor.Right+8 || r.Right<anchor.Left-8 ||
                (Math.Abs(r.Top-anchor.Bottom)>25 && Math.Abs(r.Bottom-anchor.Top)>25)) return true;
            result=window; return false;
        },IntPtr.Zero);
        return result;
    }
    public static bool PressEnter(IntPtr popup) {
        return PostMessage(popup,0x100,(IntPtr)13,(IntPtr)0x1c0001) &&
               PostMessage(popup,0x101,(IntPtr)13,new IntPtr(unchecked((int)0xc01c0001)));
    }
    public static bool ClickFirstMenuItem(IntPtr popup) {
        Rect r; if (!GetClientRect(popup,out r) || r.Right<4 || r.Bottom<8) return false;
        // Two items. Hit the center of the first visible row of this exact popup.
        var position=new IntPtr((r.Right/2) | ((r.Bottom/4)<<16));
        return PostMessage(popup,0x201,(IntPtr)1,position) && PostMessage(popup,0x202,IntPtr.Zero,position);
    }
}
'@

function Wait-Button([Diagnostics.Process]$Process,[string]$Caption,[int]$TimeoutMs=25000) {
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do {
        if ($Process.HasExited) { throw "The preview exited while finding '$Caption' ($($Process.ExitCode))." }
        $handle=[PreviewBrowserWindows]::FindButton($Process.Id,$Caption)
        if ($handle -ne [IntPtr]::Zero) { return $handle }
        Start-Sleep -Milliseconds 125
    } while ($clock.ElapsedMilliseconds -lt $TimeoutMs)
    return [IntPtr]::Zero
}

# Print just the preview form's client area. This optional evidence must never
# contain pixels from other programs or cause an otherwise good build to fail.
function Save-WindowEvidence([IntPtr]$Window,[string]$Path) {
    try {
        $bounds=[PreviewBrowserWindows+Rect]::new()
        if (![PreviewBrowserWindows]::GetClientRect($Window,[ref]$bounds) -or
            $bounds.Right -lt 320 -or $bounds.Bottom -lt 240 -or
            $bounds.Right -gt 4096 -or $bounds.Bottom -gt 4096) { return }
        Add-Type -AssemblyName System.Drawing
        $bitmap=[Drawing.Bitmap]::new($bounds.Right,$bounds.Bottom)
        try {
            $graphics=[Drawing.Graphics]::FromImage($bitmap)
            try {
                $dc=$graphics.GetHdc()
                try { $printed=[PreviewBrowserWindows]::PrintWindow($Window,$dc,3) }
                finally { $graphics.ReleaseHdc($dc) }
            } finally { $graphics.Dispose() }
            if (!$printed) { return }
            $colors=[Collections.Generic.HashSet[int]]::new()
            for ($x=2;$x -lt $bounds.Right;$x+=11) {
                for ($y=3;$y -lt $bounds.Bottom;$y+=9) {
                    [void]$colors.Add($bitmap.GetPixel($x,$y).ToArgb())
                }
            }
            if ($colors.Count -gt 12) { $bitmap.Save($Path,[Drawing.Imaging.ImageFormat]::Png) }
        } finally { $bitmap.Dispose() }
    } catch { Write-Warning "Desktop screenshot unavailable." }
}

$dest=New-Item $OutputDirectory -ItemType Directory -Force
$child=Start-Process -FilePath $file.FullName -PassThru
try {
    $settings=Wait-Button $child '设置'
    if ($settings -eq [IntPtr]::Zero) { throw 'Desktop settings button unavailable.' }
    Save-WindowEvidence ([PreviewBrowserWindows]::OwnerForm($settings)) (Join-Path $dest.FullName 'desktop-dashboard.png')
    if (![PreviewBrowserWindows]::ClickButton($settings)) { throw 'Could not open desktop settings.' }
    $clock=[Diagnostics.Stopwatch]::StartNew()
    do {
        $menu=[PreviewBrowserWindows]::FindSettingsMenu($child.Id,$settings)
        if ($menu -ne [IntPtr]::Zero) { break }
        if ($child.HasExited) { throw 'Preview exited before showing its settings menu.' }
        Start-Sleep -Milliseconds 100
    } while ($clock.ElapsedMilliseconds -lt 8000)
    if ($menu -eq [IntPtr]::Zero) { throw 'Desktop settings menu did not become visible.' }

    # The first selected menu item is 网页访问. Exercise normal menu input and
    # verify the web access dialog really opened before starting the listener.
    $null=[PreviewBrowserWindows]::PressEnter($menu)
    $start=Wait-Button $child '开启访问' 1800
    if ($start -eq [IntPtr]::Zero) {
        $menu=[PreviewBrowserWindows]::FindSettingsMenu($child.Id,$settings)
        if ($menu -ne [IntPtr]::Zero) { $null=[PreviewBrowserWindows]::ClickFirstMenuItem($menu) }
        $start=Wait-Button $child '开启访问' 7000
    }
    if ($start -eq [IntPtr]::Zero -or ![PreviewBrowserWindows]::ClickButton($start)) {
        throw 'Selecting the web access settings did not open the start control.'
    }
    Write-Output 'desktop_settings_web=1'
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
