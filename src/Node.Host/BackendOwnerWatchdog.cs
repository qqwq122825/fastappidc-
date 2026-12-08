using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace Node.Host;

/// <summary>Runs on a dedicated OS thread, independent of HTTP/UI/thread-pool progress.</summary>
internal sealed class BackendOwnerWatchdog
{
    private static BackendOwnerWatchdog? current;
    private readonly Process owner;private readonly int waitSeconds;private readonly int ownerPid;private readonly long ownerStartTicks;
    private Action? stopAction;private int orphaned,callbackStarted;
    private BackendOwnerWatchdog(Process owner,int waitSeconds){this.owner=owner;this.waitSeconds=waitSeconds;ownerPid=owner.Id;ownerStartTicks=owner.StartTime.ToUniversalTime().Ticks;}
    internal static void StartFromEnvironment()
    {
        var pidText=Environment.GetEnvironmentVariable("NODE_LAUNCHER_PID");
        var startText=Environment.GetEnvironmentVariable("NODE_LAUNCHER_START_TICKS");
        var waitText=Environment.GetEnvironmentVariable("NODE_LAUNCHER_EXIT_WAIT_SECONDS");
        if(string.IsNullOrEmpty(pidText)&&string.IsNullOrEmpty(startText)&&string.IsNullOrEmpty(waitText))return; // explicit standalone --serve
        if(!int.TryParse(pidText,NumberStyles.None,CultureInfo.InvariantCulture,out var pid)||pid<=0||pid==Environment.ProcessId||
           !long.TryParse(startText,NumberStyles.None,CultureInfo.InvariantCulture,out var ticks)||ticks<=0||
           !int.TryParse(waitText,NumberStyles.None,CultureInfo.InvariantCulture,out var wait)||wait is <1 or >60)
            throw new InvalidOperationException("后台宿主身份或退出等待参数无效，未启动无人管理的后台。");
        Process owner;
        try
        {
            owner=Process.GetProcessById(pid);
            if(owner.HasExited||owner.StartTime.ToUniversalTime().Ticks!=ticks){owner.Dispose();throw new InvalidOperationException("后台宿主已退出或身份不匹配。");}
        }
        catch(ArgumentException){throw new InvalidOperationException("后台宿主已退出，取消启动。");}
        var guard=new BackendOwnerWatchdog(owner,wait);current=guard;
        new Thread(guard.Watch){IsBackground=true,Name="BackendOwnerWatchdog"}.Start();
    }
    internal static void SetStopAction(Action action)
    {
        var guard=current;if(guard is null)return;
        Volatile.Write(ref guard.stopAction,action);
        if(Volatile.Read(ref guard.orphaned)!=0)guard.StartStopCallback();
    }
    private void StartStopCallback()
    {
        var action=Volatile.Read(ref stopAction);if(action is null||Interlocked.CompareExchange(ref callbackStarted,1,0)!=0)return;
        // A stuck Dispose/ApplicationStopping callback must never block the watchdog.
        new Thread(()=>{try{action();}catch{}}){IsBackground=true,Name="BackendOwnerLostStop"}.Start();
    }
    private bool OwnerExited()
    {
        if(OperatingSystem.IsWindows())
        {
            // Process.WaitForExit on some platforms depends on ThreadPool reaping.
            // The Windows path waits directly on the native parent handle.
            var result=WaitForSingleObject(owner.SafeHandle,200);
            if(result==0)return true;
            if(result==258)return false;
            throw new InvalidOperationException("宿主进程等待失败。");
        }
        Thread.Sleep(200);
        if(SignalProcess(ownerPid,0)!=0)return Marshal.GetLastWin32Error()==3; // ESRCH; EPERM is still alive.
        try{using var fresh=Process.GetProcessById(ownerPid);return fresh.StartTime.ToUniversalTime().Ticks!=ownerStartTicks;}
        catch(ArgumentException){return true;}
        catch(InvalidOperationException){return true;}
    }
    [DllImport("kernel32.dll",SetLastError=true)]private static extern uint WaitForSingleObject(SafeProcessHandle process,uint milliseconds);
    [DllImport("libc",EntryPoint="kill",SetLastError=true)]private static extern int SignalProcess(int pid,int signal);
    private void Watch()
    {
        while(true)
        {
            bool gone;
            try{gone=OwnerExited();}
            catch(InvalidOperationException){gone=true;}
            catch{Thread.Sleep(200);continue;}
            if(!gone)continue;
            Interlocked.Exchange(ref orphaned,1);StartStopCallback();
            var deadline=Stopwatch.GetTimestamp()+(long)waitSeconds*Stopwatch.Frequency;
            while(Stopwatch.GetTimestamp()<deadline)Thread.Sleep(50);
            // Deliberately bypass ProcessExit/finally: those may be the stuck code.
            // Kill ONLY this orphaned backend, never scan or kill by executable name.
            try{Process.GetCurrentProcess().Kill();}
            catch{Environment.FailFast("Orphaned backend could not terminate itself.");}
            return;
        }
    }
}
