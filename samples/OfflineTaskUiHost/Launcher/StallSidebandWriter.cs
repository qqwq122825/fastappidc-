using System.Text.Json;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Node.Contracts;
using Node.Engine;
namespace Node.Host;

// Out-of-band diagnostic transport for a separate launcher process. Activated by
// a short-lived local request file, never by an account/HTTP request. No task data,
// tokens, routes, file names or exception messages enter these files.
internal sealed class StallSidebandWriter:IDisposable
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private readonly CancellationTokenSource stop=new();private readonly Thread thread;
    internal StallSidebandWriter(string directory,DataFileWorkspace workspace)
    {
        thread=new Thread(()=>
        {
            using var process=Process.GetCurrentProcess();long previousAt=0;double previousCpu=0,previousGc=0;MachineTimes? previousMachine=null;
            while(!stop.IsCancellationRequested)
            {
                var captureActive=false;
                try
                {
                    var requestPath=Path.Combine(directory,"sideband-request.json");
                    if(File.Exists(requestPath))
                    {
                        var request=ReadSmall<SidebandRequest>(requestPath);
                        if(request is not null&&request.Pid==Environment.ProcessId&&request.UntilUtc>DateTimeOffset.UtcNow&&request.UntilUtc<DateTimeOffset.UtcNow.AddMinutes(2))
                        {
                            captureActive=true;
                            var work=workspace.CaptureSidebandSnapshot(request.TaskId);
                            var now=Stopwatch.GetTimestamp();process.Refresh();var cpu=process.TotalProcessorTime.TotalMilliseconds;var interval=previousAt==0?0:Stopwatch.GetElapsedTime(previousAt,now).TotalMilliseconds;
                            var totalGc=GC.GetTotalPauseDuration().TotalMilliseconds;var gc=GC.GetGCMemoryInfo();var machine=ReadMachineTimes();double? machinePercent=null;
                            if(machine is { } current&&previousMachine is { } old&&current.Total>old.Total&&current.Idle>=old.Idle)machinePercent=Math.Clamp(100d*(1-(current.Idle-old.Idle)/(double)(current.Total-old.Total)),0,100);
                            var cores=interval>=250&&cpu>=previousCpu?(cpu-previousCpu)/interval:(double?)null;
                            var frame=new StallSidebandFrame{Utc=DateTimeOffset.UtcNow,Pid=Environment.ProcessId,BuildVersion=typeof(StallSidebandWriter).Assembly.GetName().Version?.ToString()??"",TaskCorrelationId=request.TaskId,Work=work,ProbeTimings=StallProbeTimeline.Snapshot(),
                                ProcessCpuPercent=cores is { } c?Math.Clamp(c/Math.Max(1,Environment.ProcessorCount)*100,0,100):null,EffectiveCpuCores=cores,MachineCpuPercent=machinePercent,ObservationIntervalMs=interval,SamplerDelayMs=interval==0?0:Math.Max(0,interval-500),
                                WorkingSetBytes=process.WorkingSet64,ManagedBytes=GC.GetTotalMemory(false),Gen2Collections=GC.CollectionCount(2),GcTotalPauseMs=totalGc,GcPauseDeltaMs=previousAt==0?null:Math.Max(0,totalGc-previousGc),LastGcIndex=gc.Index,LastGcPauseMs=gc.PauseDurations.ToArray().Sum(x=>x.TotalMilliseconds),ThreadPoolThreads=ThreadPool.ThreadCount,ThreadPoolPending=ThreadPool.PendingWorkItemCount};
                            previousAt=now;previousCpu=cpu;previousGc=totalGc;previousMachine=machine;
                            AtomicWrite(Path.Combine(directory,"sideband-snapshot.json"),frame);
                        }
                    }
                }
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException){/* no business failure or raw text logging */}
                // A new sampling session must not average CPU over the inactive gap.
                // Genuine long pauses DURING an active capture retain their full interval.
                if(!captureActive){previousAt=0;previousCpu=0;previousGc=0;previousMachine=null;}
                stop.Token.WaitHandle.WaitOne(500);
            }
        }){IsBackground=true,Name="Stall diagnostic sideband"};thread.Start();
    }
    internal static void Request(string directory,int pid,string taskId)
        =>AtomicWrite(Path.Combine(directory,"sideband-request.json"),new SidebandRequest(pid,taskId,DateTimeOffset.UtcNow.AddSeconds(45)));
    internal static StallSidebandReading? Read(string directory,int pid,string taskId)
    {
        try
        {
            var frame=ReadSmall<StallSidebandFrame>(Path.Combine(directory,"sideband-snapshot.json"));
            if(frame is null||pid<=0||frame.Pid!=pid||frame.TaskCorrelationId!=taskId)return null;
            var age=Math.Max(0,(DateTimeOffset.UtcNow-frame.Utc).TotalMilliseconds);
            return new(){AgeMs=age,Fresh=age<=3000,Frame=frame};
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException){return null;}
    }
    private static T? ReadSmall<T>(string path)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        if(file.Length>131072)throw new IOException("Diagnostic frame exceeds cap.");return JsonSerializer.Deserialize<T>(file,Json);
    }
    private static void AtomicWrite<T>(string path,T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);var tmp=path+".tmp-"+Guid.NewGuid().ToString("N");
        try{File.WriteAllText(tmp,JsonSerializer.Serialize(value,Json));File.Move(tmp,path,true);}finally{try{File.Delete(tmp);}catch(IOException){}}
    }
    private readonly record struct MachineTimes(ulong Idle,ulong Total);
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle,out ulong kernel,out ulong user);
    private static MachineTimes? ReadMachineTimes()
    {
        // Kernel includes idle time. Non-Windows fixtures explicitly report null,
        // never substitute process CPU for total-machine CPU.
        if(!OperatingSystem.IsWindows()||!GetSystemTimes(out var idle,out var kernel,out var user))return null;
        return new(idle,kernel+user);
    }
    public void Dispose(){stop.Cancel();if(thread.Join(1500))stop.Dispose();}
    private sealed record SidebandRequest(int Pid,string TaskId,DateTimeOffset UntilUtc);
}
