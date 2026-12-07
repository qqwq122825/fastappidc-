# Smoke-test only private copies of the released EXE, using normal desktop file
# dialogs. No application data or processes outside this fixture are modified.
[CmdletBinding()]
param([Parameter(Mandatory=$true,Position=0)][Alias('ExePath')][string]$Exe)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true') { throw 'Expected an isolated Windows CI runner.' }
$source=Get-Item -LiteralPath $Exe
if ($source.PSIsContainer -or $source.Name -cne 'SingleProcessPreview.exe') { throw 'Expected packaged preview.' }

Add-Type @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class PortableUi {
    delegate bool EnumCB(IntPtr hwnd,IntPtr arg);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumCB cb,IntPtr arg);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent,EnumCB cb,IntPtr arg);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out uint pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h,StringBuilder s,int n);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll")] static extern int GetDlgCtrlID(IntPtr h);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageTimeoutW")]
    static extern IntPtr GetTextMsg(IntPtr h,uint msg,UIntPtr wp,StringBuilder lp,uint flags,uint timeout,out UIntPtr result);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageTimeoutW")]
    static extern IntPtr SetTextMsg(IntPtr h,uint msg,UIntPtr wp,string lp,uint flags,uint timeout,out UIntPtr result);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h,uint msg,IntPtr wp,IntPtr lp);
    static string ClassOf(IntPtr h) { var s=new StringBuilder(256);GetClassName(h,s,s.Capacity);return s.ToString(); }
    static string TextOf(IntPtr h) {
        var s=new StringBuilder(256);UIntPtr ignore;
        GetTextMsg(h,0x0d,(UIntPtr)(uint)s.Capacity,s,2,500,out ignore);return s.ToString();
    }
    static IntPtr Find(int owner,Func<IntPtr,IntPtr> match) {
        var found=IntPtr.Zero;
        EnumWindows(delegate(IntPtr h,IntPtr arg){
            uint pid;GetWindowThreadProcessId(h,out pid);
            if(pid==(uint)owner && IsWindowVisible(h)) found=match(h);
            return found==IntPtr.Zero;
        },IntPtr.Zero);
        return found;
    }
    public static bool ClickButton(int owner,string title) {
        var h=Find(owner,delegate(IntPtr top){
            var found=IntPtr.Zero;
            if(!IsWindowEnabled(top)) return found;
            EnumChildWindows(top,delegate(IntPtr child,IntPtr arg){
                if(IsWindowVisible(child) && IsWindowEnabled(child) &&
                   ClassOf(child).IndexOf("BUTTON",StringComparison.OrdinalIgnoreCase)>=0 &&
                   TextOf(child)==title) found=child;
                return found==IntPtr.Zero;
            },IntPtr.Zero);
            return found;
        });
        return h!=IntPtr.Zero && PostMessage(h,0xf5,IntPtr.Zero,IntPtr.Zero);
    }
    public static bool SubmitFixture(int owner,string path) {
        var dlg=Find(owner,h=>ClassOf(h)=="#32770" && TextOf(h)=="选择合成 TXT 或连续序号样例"?h:IntPtr.Zero);
        if(dlg==IntPtr.Zero) return false;
        // Standard file-name edit or its ComboBox ancestor. Exclude the shell
        // dialog's independent search box and address control.
        var edit=IntPtr.Zero;var candidate=IntPtr.Zero;int candidates=0;var ok=IntPtr.Zero;
        EnumChildWindows(dlg,delegate(IntPtr h,IntPtr arg){
            if(!IsWindowVisible(h)) return true;
            string cls=ClassOf(h);
            if(cls.Equals("Button",StringComparison.OrdinalIgnoreCase) && GetDlgCtrlID(h)==1) ok=h;
            if(cls.Equals("Edit",StringComparison.OrdinalIgnoreCase)) {
                bool combo=false;
                for(var p=h;p!=dlg && p!=IntPtr.Zero;p=GetParent(p)) {
                    int id=GetDlgCtrlID(p);
                    if(id==0x47c || id==0x480) { edit=h;break; }
                    if(ClassOf(p).StartsWith("ComboBox",StringComparison.OrdinalIgnoreCase)) combo=true;
                }
                if(combo) {candidate=h;candidates++;}
            }
            return true;
        },IntPtr.Zero);
        if(edit==IntPtr.Zero && candidates==1) edit=candidate;
        if(edit==IntPtr.Zero) return false;
        UIntPtr result;
        if(SetTextMsg(edit,0xc,UIntPtr.Zero,path,2,1000,out result)==IntPtr.Zero ||
           !String.Equals(TextOf(edit),path,StringComparison.OrdinalIgnoreCase)) return false;
        return ok!=IntPtr.Zero ? PostMessage(ok,0xf5,IntPtr.Zero,IntPtr.Zero)
                               : PostMessage(dlg,0x111,(IntPtr)1,IntPtr.Zero);
    }
}
public static class PortableDb {
    const string Lib="winsqlite3.dll";
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_open_v2(
      [MarshalAs(UnmanagedType.LPUTF8Str)] string file,out IntPtr db,int flags,IntPtr vfs);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_close_v2(IntPtr db);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_prepare_v2(
      IntPtr db,[MarshalAs(UnmanagedType.LPUTF8Str)]string sql,int length,out IntPtr stmt,IntPtr tail);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_column_int(IntPtr stmt,int column);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_finalize(IntPtr stmt);
    public static bool Matches(string file,int rows) {
        IntPtr db=IntPtr.Zero,stmt=IntPtr.Zero;
        try {
            if(sqlite3_open_v2(file,out db,1,IntPtr.Zero)!=0) return false; // read-only
            if(sqlite3_prepare_v2(db,"SELECT State,Total,(SELECT count(*) FROM Results),(SELECT count(DISTINCT Number) FROM Results) FROM SimulationMeta WHERE Id=1",
               -1,out stmt,IntPtr.Zero)!=0 || sqlite3_step(stmt)!=100) return false;
            return sqlite3_column_int(stmt,0)==1 && sqlite3_column_int(stmt,1)==rows &&
                   sqlite3_column_int(stmt,2)==rows && sqlite3_column_int(stmt,3)==rows;
        } finally { if(stmt!=IntPtr.Zero) sqlite3_finalize(stmt); if(db!=IntPtr.Zero) sqlite3_close_v2(db); }
    }
}
'@

function Wait-Stage($Proc,[string]$Name,[scriptblock]$Predicate,[int]$Seconds=35) {
    $timer=[Diagnostics.Stopwatch]::StartNew()
    do {
        if ($Proc.HasExited) { throw "Preview exited at $Name ($($Proc.ExitCode))." }
        $value=& $Predicate
        if ($value) { return $value }
        Start-Sleep -Milliseconds 150
    } while ($timer.Elapsed.TotalSeconds -lt $Seconds)
    throw "Timeout at $Name for the fixture process."
}
function Read-SharedText([string]$Path) {
    $file=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
    try {
        $reader=[IO.StreamReader]::new($file)
        try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally { $file.Dispose() }
}
function Read-Trace([string]$Path) {
    $s=Read-SharedText $Path
    $end=$s.LastIndexOf([char]10)
    if ($end -ge 0) {
        foreach ($line in $s.Substring(0,$end).Split([char]10)) {
            if ($line.Trim().Length) { ConvertFrom-Json -AsHashtable -InputObject $line }
        }
    }
}
function Get-TraceSession($Proc,[string]$InstanceRoot) {
    $traces=Join-Path $InstanceRoot 'logs/debug'
    Wait-Stage $Proc 'matching independent startup trace' {
        if (!(Test-Path -LiteralPath $traces -PathType Container)) { return $false }
        foreach ($file in @(Get-ChildItem -LiteralPath $traces -Filter 'trace-*.jsonl' -File)) {
            $rows=@(Read-Trace $file.FullName)
            if (!$rows.Length -or $rows[0].type -ne 'session_start' -or $rows[0].pid -ne $Proc.Id) {continue}
            foreach ($record in $rows) {
                if ($record.session -ne $rows[0].session) { throw 'Mixed trace sessions.' }
                if ($record.type -eq 'sample' -and $record.ui_age_ms -ne $null -and !$record.ui_stalled) {
                    return $file.FullName
                }
            }
        }
        return $false
    }
}
function Launch-Fresh([string]$Image,[string]$Work) {
    $pi=[Diagnostics.ProcessStartInfo]::new()
    $pi.FileName=$Image; $pi.UseShellExecute=$false; $pi.WorkingDirectory=$Work
    $pi.ArgumentList.Add('--debug')
    $proc=[Diagnostics.Process]::Start($pi)
    $children.Add($proc)
    return $proc
}
function Run-Sample($Proc,[int]$Count,[string]$InstanceRoot,[string]$Work) {
    $fixture=Join-Path $Work ("样例-$Count.txt")
    $lines=@(for ($n=1;$n -le $Count;$n++) {"demo00$n----mock00$n"})
    [IO.File]::WriteAllLines($fixture,[string[]]$lines,[Text.UTF8Encoding]::new($false))
    $null=Wait-Stage $Proc 'select TXT' {[PortableUi]::ClickButton($Proc.Id,'选择 TXT')}
    $null=Wait-Stage $Proc 'select synthetic file' {[PortableUi]::SubmitFixture($Proc.Id,$fixture)} 12
    $null=Wait-Stage $Proc 'start task' {[PortableUi]::ClickButton($Proc.Id,'开始任务')} 12
    $tasks=Join-Path $InstanceRoot 'data/task'
    return Wait-Stage $Proc 'committed SQLite file in assigned instance' {
        if (!(Test-Path -LiteralPath $tasks -PathType Container)) {return $false}
        $db=@(Get-ChildItem -LiteralPath $tasks -Filter '*.db' -File)
        if ($db.Length -gt 1) {throw 'Unexpected second database for a single fixture task.'}
        if ($db.Length -eq 1 -and [PortableDb]::Matches($db[0].FullName,$Count)) {return $db[0].FullName}
        return $false
    }
}

$base=[IO.Directory]::CreateTempSubdirectory('PreviewMulti-').FullName
$children=[Collections.Generic.List[Diagnostics.Process]]::new()
try {
    $bin=[IO.Directory]::CreateDirectory((Join-Path $base '发布 文件')).FullName
    $work=[IO.Directory]::CreateDirectory((Join-Path $base '单独的启动目录')).FullName
    $stemA='演示 A'; $stemB='演示 B'
    $imageA=Join-Path $bin ($stemA+'.exe'); $imageB=Join-Path $bin ($stemB+'.exe')
    [IO.File]::Copy($source.FullName,$imageA,$false)
    [IO.File]::Copy($source.FullName,$imageB,$false)
    $rootA=Join-Path $bin $stemA; $second=Join-Path $rootA 'instances/2'; $rootB=Join-Path $bin $stemB
    $one=Launch-Fresh $imageA $work; $trace1=Get-TraceSession $one $rootA
    $two=Launch-Fresh $imageA $work; $trace2=Get-TraceSession $two $second
    $other=Launch-Fresh $imageB $work; $traceB=Get-TraceSession $other $rootB
    $db1=Run-Sample $one 2 $rootA $work
    $db2=Run-Sample $two 3 $second $work
    foreach ($pair in @(@($one,$trace1,2),@($two,$trace2,3))) {
        $proc,$trace,$count=$pair
        $null=Wait-Stage $proc 'committed count in matching PID trace' {
            $rows=@(Read-Trace $trace)
            return @($rows | Where-Object { $_.type -eq 'sample' -and $_.returned -eq $count -and $_.committed -eq $count }).Length -gt 0
        } 10
    }
    foreach ($task in @(@($one,$rootA,2),@($two,$second,3))) {
        $proc,$storage,$count=$task
        $run=Join-Path $storage 'logs/run.log'
        $null=Wait-Stage $proc 'runtime log for this exact task' {
            (Test-Path -LiteralPath $run -PathType Leaf) -and
                (Read-SharedText $run).Contains(" Completed total=$count completed=$count ")
        } 8
    }
    $one.Kill($false)
    if (!$one.WaitForExit(5000)) { throw 'First instance did not exit.' }
    $before=@(Read-Trace $trace2).Length
    $again=Launch-Fresh $imageA $work; $trace3=Get-TraceSession $again $rootA
    if ($trace1 -eq $trace3 -or $two.HasExited -or $other.HasExited) { throw 'A sibling stopped or the root trace was reused.' }
    $null=Wait-Stage $two 'sibling heartbeat after root restart' { @(Read-Trace $trace2).Length -gt $before } 8
    if (!([PortableDb]::Matches($db1,2)) -or !([PortableDb]::Matches($db2,3))) { throw 'Restart changed a retained database.' }
    if (@(Get-ChildItem -LiteralPath (Join-Path $rootA 'data/task') -Filter '*.db' -File).Length -ne 1 -or
        @(Get-ChildItem -LiteralPath (Join-Path $rootB 'data/task') -Filter '*.db' -File -ErrorAction SilentlyContinue).Length -gt 0) {
        throw 'An idle instance created an unexpected task database.'
    }
    if ((Test-Path -LiteralPath (Join-Path $work $stemA)) -or (Test-Path -LiteralPath (Join-Path $work $stemB))) {
        throw 'A storage directory was derived from the working directory.'
    }
    Write-Output 'portable_multi_process_ok=1 portable_simultaneous_processes=3 portable_real_gui_task_dbs=2 portable_run_logs=2 portable_renamed_exes=2 portable_root_reuse=1 portable_trace_pids=4'
} finally {
    # Only processes started by this isolated fixture and the private root it created.
    foreach ($p in $children) { try { if (!$p.HasExited) {$p.Kill($false);$null=$p.WaitForExit(5000)} } finally {$p.Dispose()} }
    [IO.Directory]::Delete($base,$true)
}
exit 0
