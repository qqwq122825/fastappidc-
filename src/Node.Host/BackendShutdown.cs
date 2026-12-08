using System.Diagnostics;
namespace Node.Host;

internal readonly record struct BackendStopResult(bool Forced,bool AlreadyExited);

/// <summary>Bound shutdown request, graceful drain and exit confirmation separately.</summary>
internal static class BackendShutdown
{
    internal static async Task<BackendStopResult> StopAsync(Process process,Func<CancellationToken,Task>? requestShutdown,bool forceKill=true,int graceWaitSeconds=5)
    {
        if(graceWaitSeconds is <1 or >60)throw new ArgumentOutOfRangeException(nameof(graceWaitSeconds));
        var clock=Stopwatch.StartNew();
        var totalWait=TimeSpan.FromSeconds(graceWaitSeconds);
        if(process.HasExited)return new(false,true);
        if(requestShutdown is not null)
        {
            using var requestStop=new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(2,graceWaitSeconds)));
            try
            {
                // WaitAsync also bounds a handler that ignores cancellation.
                var request=requestShutdown(requestStop.Token);
                _=request.ContinueWith(t=>{_=t.Exception;},CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
                await request.WaitAsync(requestStop.Token);
            }
            catch(OperationCanceledException){RunLog.Warn("service","shutdown-request-timeout");}
            catch(Exception error)when(error is not (OutOfMemoryException or AccessViolationException))
            {RunLog.Error("service","shutdown-request-failed",error);}
        }
        if(process.HasExited)return new(false,false);
        // One absolute budget includes the HTTP request: 2s + remaining 3s,
        // never 2s + another 5s when the configured total is five seconds.
        var remaining=totalWait-clock.Elapsed;
        if(remaining>TimeSpan.Zero)
        {
            using var grace=new CancellationTokenSource(remaining);
            try{await process.WaitForExitAsync(grace.Token);return new(false,false);}
            catch(OperationCanceledException)when(grace.IsCancellationRequested){}
        }
        if(process.HasExited)return new(false,false);
        if(!forceKill)throw new TimeoutException("后台仍未退出；已关闭超时强杀，窗口将保留。可在设置中开启强杀后重试。");
        RunLog.Warn("service","shutdown-force-owned-tree",$"pid={process.Id}");
        try{process.Kill(entireProcessTree:true);}
        catch(InvalidOperationException)when(process.HasExited){return new(false,false);}
        using var killed=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try{await process.WaitForExitAsync(killed.Token);}
        catch(OperationCanceledException)when(killed.IsCancellationRequested)
        {throw new TimeoutException("后台退出尚未确认；保留窗口与进程句柄，请重试或检查权限。");}
        if(!process.HasExited)throw new InvalidOperationException("后台退出尚未确认。");
        return new(true,false);
    }
}
