using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace Node.Host;

/// <summary>The kernel closes this non-inherited handle if the launcher exits/crashes.</summary>
internal sealed class BackendProcessLifetime : IDisposable
{
    private readonly SafeFileHandle job;
    private BackendProcessLifetime(SafeFileHandle job)=>this.job=job;
    internal static BackendProcessLifetime? Attach(Process process)
    {
        if(!OperatingSystem.IsWindows())return null;
        var handle=CreateJobObject(IntPtr.Zero,null);
        if(handle.IsInvalid){var error=Marshal.GetLastWin32Error();handle.Dispose();throw new Win32Exception(error,"无法创建后台进程生命周期保护。");}
        try
        {
            var limits=new ExtendedLimits();limits.Basic.LimitFlags=0x00002000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if(!SetInformationJobObject(handle,9,ref limits,(uint)Marshal.SizeOf<ExtendedLimits>()))
                throw new Win32Exception(Marshal.GetLastWin32Error(),"无法设置后台退出保护。");
            if(!AssignProcessToJobObject(handle,process.SafeHandle))
                throw new Win32Exception(Marshal.GetLastWin32Error(),"无法绑定后台进程；未将其作为无人管理服务继续运行。");
            return new(handle);
        }
        catch{handle.Dispose();throw;}
    }
    public void Dispose()=>job.Dispose();
    [StructLayout(LayoutKind.Sequential)]private struct BasicLimits
    {
        public long PerProcessUserTime,PerJobUserTime;public uint LimitFlags;
        public UIntPtr MinimumWorkingSet,MaximumWorkingSet;public uint ActiveProcessLimit;
        public UIntPtr Affinity;public uint PriorityClass,SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]private struct IoCounters
    {public ulong ReadOperations,WriteOperations,OtherOperations,ReadBytes,WriteBytes,OtherBytes;}
    [StructLayout(LayoutKind.Sequential)]private struct ExtendedLimits
    {public BasicLimits Basic;public IoCounters Io;public UIntPtr ProcessMemory,JobMemory,PeakProcessMemory,PeakJobMemory;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]private static extern SafeFileHandle CreateJobObject(IntPtr attributes,string? name);
    [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]private static extern bool SetInformationJobObject(SafeFileHandle job,int infoClass,ref ExtendedLimits limits,uint length);
    [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]private static extern bool AssignProcessToJobObject(SafeFileHandle job,SafeProcessHandle process);
}
