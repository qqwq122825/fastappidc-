using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Node.Contracts;
namespace Node.Host;

internal sealed record StallCaptureResult(string Path,int Samples,string[] Signals);
internal static class StallDiagnosticCapture
{
    // Pure aggregate observations, NOT a root-cause verdict. Persist each point so a
    // later hang/close cannot erase the already captured evidence.
    internal static async Task<StallCaptureResult> CaptureAsync(string path,
        Func<CancellationToken,Task<StallBackendSnapshot>> probe,Func<long> uiHeartbeat,
        int samples=10,int intervalMs=1000,int timeoutMs=1500,CancellationToken token=default,Func<StallSidebandReading?>? sideband=null,Func<string,CancellationToken,Task<StallBackendSnapshot>>? correlatedProbe=null,int recoveryWindowMs=10000)
    {
        if(recoveryWindowMs is <0 or >30000)throw new ArgumentOutOfRangeException(nameof(recoveryWindowMs));
        if(samples is <1 or >30||intervalMs is <50 or >2000||timeoutMs is <50 or >3000)throw new ArgumentOutOfRangeException();
        var signals=new HashSet<string>(StringComparer.Ordinal);var clock=Stopwatch.StartNew();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        await using var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read,8192,true);
        await using var writer=new StreamWriter(file,new UTF8Encoding(false));
        var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);
        async Task Write(object value){await writer.WriteLineAsync(JsonSerializer.Serialize(value,json));await writer.FlushAsync();}
        await Write(new{kind="header",version=3,timestampNote="UTC correlates events only; compare client/server monotonic durations, not unsynchronised clocks. ServerReady excludes JSON/send; response completion is recovered via sideband.",buildVersion=typeof(StallDiagnosticCapture).Assembly.GetName().Version?.ToString()??"",scope="aggregate-only; signals are clues, not root causes",requestedSamples=samples});
        long lastCommitted=-1;double lastCommitAt=0;var count=0;var probeIds=new HashSet<string>();
        StallBackendSnapshot? previous=null;double previousAt=0;
        try
        {
            for(var i=0;i<samples;i++)
            {
                token.ThrowIfCancellationRequested();
                var probeRequestId=Guid.NewGuid().ToString("N");probeIds.Add(probeRequestId);var clientSentUtc=DateTimeOffset.UtcNow;var started=Stopwatch.GetTimestamp();StallBackendSnapshot? backend=null;var error="";
                using(var budget=CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    budget.CancelAfter(timeoutMs);
                    try
                    {
                        // WaitAsync bounds even a broken probe that ignores cancellation.
                        var pending=correlatedProbe is null?probe(budget.Token):correlatedProbe(probeRequestId,budget.Token);
                        _=pending.ContinueWith(t=>{_=t.Exception;},CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
                        backend=await pending.WaitAsync(budget.Token);
                    }
                    catch(OperationCanceledException)when(!token.IsCancellationRequested){error="BackendTimeout";signals.Add(error);}
                    catch(Exception failure)when(!token.IsCancellationRequested){error=failure is HttpRequestException?"BackendHttpFailure":"BackendProbeFailure";signals.Add(error);}
                }
                var clientCompletedUtc=DateTimeOffset.UtcNow;DateTimeOffset? clientReceivedUtc=backend is null?null:clientCompletedUtc;var clientRoundTripMs=Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                bool? correlationMatched=backend?.ProbeTiming is {} timing?timing.RequestId==probeRequestId:null;
                if(correlationMatched==false)signals.Add("ProbeCorrelationMismatch");
                var heartbeatAge=Math.Max(0,Stopwatch.GetElapsedTime(uiHeartbeat()).TotalMilliseconds);
                if(heartbeatAge>=2000)signals.Add("UiHeartbeatDelayed");
                long? requestStartedDelta=null,requestEndedDelta=null;double? processCpuPercent=null;
                if(backend is { } b)
                {
                    var w=b.Work;
                    if(previous is { } prior&&prior.Pid==b.Pid)
                    {
                        var elapsed=clock.Elapsed.TotalMilliseconds-previousAt;
                        if(elapsed>=250&&b.CpuTotalMs>=prior.CpuTotalMs)
                            processCpuPercent=(b.CpuTotalMs-prior.CpuTotalMs)/elapsed/Math.Max(1,b.ProcessorCount)*100;
                        if(w.Availability=="Available"&&prior.Work.Availability=="Available")
                        {
                            requestStartedDelta=Math.Max(0,w.Requests.Started-prior.Work.Requests.Started);
                            requestEndedDelta=Math.Max(0,w.Requests.Ended-prior.Work.Requests.Ended);
                            if(requestEndedDelta>0)signals.Add("RequestsTurningOver");
                        }
                    }
                    previous=b;previousAt=clock.Elapsed.TotalMilliseconds;
                    if(w.Availability=="WorkspaceLockBusy")signals.Add("WorkspaceLockBusy");
                    if(b.FileGateHeldMs>=2000&&(b.FileGateActive||b.FileGateWaiting>0))signals.Add("FileApiGateHeld");
                    if(w.Availability=="Available"&&w.State=="Running"&&!w.Paused&&!w.Stopping)
                    {
                        if(lastCommitted!=w.RowsCommitted){lastCommitted=w.RowsCommitted;lastCommitAt=clock.Elapsed.TotalMilliseconds;}
                        if(clock.Elapsed.TotalMilliseconds-lastCommitAt>=2000)
                        {
                            if(w.ResultsAwaitingCommit>0)signals.Add("OrderedCommitBacklog");
                            if(w.UsesProxy&&w.ProxyUsable==0)signals.Add("ProxyPoolUnavailable");
                            if(w.UsesDevices&&w.DeviceIdle==0&&w.InFlight==0)signals.Add("DevicePreparationWait");
                            if(w.RowsRead==w.RowsCommitted&&w.InFlight==0)signals.Add("NoAdmittedRows");
                        }
                        foreach(var stage in w.ActiveRequests.Where(x=>x.OldestMs>=2000))signals.Add("ActiveRequest/"+stage.Stage);
                    }
                    else {lastCommitted=-1;lastCommitAt=clock.Elapsed.TotalMilliseconds;}
                }
                StallSidebandReading? sidebandReading=null;
                try{sidebandReading=sideband?.Invoke();}catch(Exception failure)when(failure is IOException or UnauthorizedAccessException or JsonException){signals.Add("SidebandReadFailed");}
                if(sidebandReading is not null)signals.Add(sidebandReading.Fresh?"SidebandAvailable":"SidebandStale");
                await Write(new{kind="sample",probeRequestId,clientSentUtc,clientReceivedUtc,clientCompletedUtc,clientRoundTripMs,correlationMatched,sideband=sidebandReading,index=i,elapsedMs=clock.Elapsed.TotalMilliseconds,uiHeartbeatAgeMs=heartbeatAge,
                    backendRoundTripMs=Stopwatch.GetElapsedTime(started).TotalMilliseconds,requestStartedDelta,requestEndedDelta,processCpuPercent,error,backend});count++;
                if(i+1<samples)
                {
                    // Do not catch up overdue points with millisecond bursts: that
                    // produced noisy >100% CPU readings and too little useful coverage.
                    var wait=intervalMs-Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if(wait>0)await Task.Delay(TimeSpan.FromMilliseconds(wait),token);
                }
            }
        }
        catch(OperationCanceledException)when(token.IsCancellationRequested){signals.Add("CaptureCancelled");}
        StallSidebandReading? sidebandTimingTail=null;
        if(correlatedProbe is not null&&sideband is not null)
        {
            var recovery=Stopwatch.StartNew();
            do
            {
                try{sidebandTimingTail=sideband();}catch(Exception failure)when(failure is IOException or UnauthorizedAccessException or JsonException){signals.Add("SidebandReadFailed");}
                if(sidebandTimingTail is {Fresh:true} tail&&probeIds.All(id=>tail.Frame.ProbeTimings.Any(t=>t.RequestId==id&&t.ServerResponseCompletedUtc is not null)))break;
                if(token.IsCancellationRequested||recovery.ElapsedMilliseconds>=recoveryWindowMs)break;
                await Task.Delay(100,CancellationToken.None);
            }while(true);
        }
        var result=new StallCaptureResult(System.IO.Path.GetFullPath(path),count,signals.Order(StringComparer.Ordinal).ToArray());
        await Write(new{kind="summary",samples=count,signals=result.Signals,sidebandTimingTail});return result;
    }
}
