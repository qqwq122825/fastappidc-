using System.Diagnostics;
using System.Net.Sockets;
namespace Node.Engine.Verification;

public sealed class RequestStageTimeoutException(string stage,TimeSpan timeout,Exception cause)
    : TimeoutException($"阶段“{stage}”超时（本阶段限时{timeout.TotalSeconds:0.###}秒）",cause)
{
    public string Stage {get;}=stage;
    public TimeSpan Timeout {get;}=timeout;
}
public sealed record RequestStageObservation(long LineNumber,int Attempt,string ProxyAddress,string Stage,string Outcome,string Detail,double DurationMs,double TimeoutSeconds)
{
    /// <summary>Short id that keys the untruncated detail in error-details.jsonl ("" when none).</summary>
    public string ErrorId {get;init;}="";
    /// <summary>stage_budget / user_cancel / connect_timeout / http / exception / unknown.</summary>
    public string FailureKind {get;init;}="";
    public bool Truncated {get;init;}
}

/// <summary>Fresh budget per request, with execution-context-local route/row attribution.</summary>
public sealed class RequestStageRunner(TimeSpan timeout)
{
    public int CurrentAttempt=>context.Value?.Attempt??1;
    /// <summary>当前作用域绑定的 worker 槽位（-1 表示未绑定）；会话命名、诊断都用它。</summary>
    public int CurrentWorkerSlot=>context.Value?.WorkerSlot??-1;
    public TimeSpan Timeout {get;}=timeout>TimeSpan.Zero?timeout:throw new ArgumentOutOfRangeException(nameof(timeout));
    private sealed record Context(long Line,int Attempt,string Proxy,int WorkerSlot=-1);
    private readonly AsyncLocal<Context?> context=new();
    public Func<RequestStageObservation,ValueTask>? Observer {get;set;}
    /// <summary>Receives (id, untruncated detail) when a detail no longer fits the trace field.</summary>
    public Action<string,string>? DetailSink {get;set;}
    private long nextErrorId;
    public const int SummaryLimit=480;
    public const int DetailLimit=8192;
    public Action<string,int>? ActivityChanged {get;set;}
    public Action<long>? Progress {get;set;}
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long,(long Row,int Attempt,string Stage,long Started,int WorkerSlot)> activeRequests=new();
    private long nextRequest,requestsStarted,requestsEnded,requestsFailed,requestsTimedOut,requestsCancelled;
    public Node.Contracts.RequestActivityTotals CaptureRequestTotals()=>new(
        Interlocked.Read(ref requestsStarted),Interlocked.Read(ref requestsEnded),
        Interlocked.Read(ref requestsFailed),Interlocked.Read(ref requestsTimedOut),Interlocked.Read(ref requestsCancelled));
    // Only known code-owned stage names leave the process; custom strings may contain secrets.
    private static string DiagnosticStage(string stage)=>stage switch
    {
        "读取账号" or "GSA/init" or "GSA/complete" or "公共头/get_headers" or
        "设备注册/lookup" or "设备注册/WebSocket连接" or "设备注册/WebSocket响应" or
        "设备注册/WebSocket发送" or "设备注册/startMachineProvisioning" or
        "设备注册/finishMachineProvisioning" => stage,
        _=>"OtherRequest"
    };
    public bool HasActiveRequestWithinBudget(long row)
    {
        var now=Stopwatch.GetTimestamp();
        return activeRequests.Values.Any(r=>r.Row==row&&Stopwatch.GetElapsedTime(r.Started,now)<Timeout);
    }
    private void NotifyProgress(long row){try{Progress?.Invoke(row);}catch{}}
    public List<Node.Contracts.ActiveRequestSample> CaptureActiveRequests()
    {
        var now=Stopwatch.GetTimestamp();
        return activeRequests.Values.GroupBy(x=>DiagnosticStage(x.Stage))
            .Select(g=>new Node.Contracts.ActiveRequestSample(g.Key,g.Count(),Math.Max(0,(now-g.Min(x=>x.Started))*1000d/Stopwatch.Frequency)))
            .OrderByDescending(x=>x.OldestMs).ToList();
    }
    // Manual diagnostic only: reuse existing active-request tracking, no per-request log.
    public List<Node.Contracts.HeadRequestSample> CaptureHeadRequests(long row)
    {
        if(row<=0)return [];
        var now=Stopwatch.GetTimestamp();
        return activeRequests.Values.Where(x=>x.Row==row).OrderBy(x=>x.Started).Take(8)
            .Select(x=>new Node.Contracts.HeadRequestSample(DiagnosticStage(x.Stage),x.Attempt,Math.Max(0,Stopwatch.GetElapsedTime(x.Started,now).TotalMilliseconds),Timeout.TotalMilliseconds)).ToList();
    }
    private sealed class Scope(RequestStageRunner owner,Context? previous):IDisposable
    {public void Dispose()=>owner.context.Value=previous;}
    public IDisposable BeginScope(long line,int attempt,string proxy)
    {var previous=context.Value;context.Value=new(line,attempt,proxy,previous?.WorkerSlot??-1);return new Scope(this,previous);}
    public IDisposable BeginWorkerScope(int slot)
    {var previous=context.Value;context.Value=new(previous?.Line??0,previous?.Attempt??1,previous?.Proxy??"",slot);return new Scope(this,previous);}
    public List<Node.Contracts.WorkerStageSample> CaptureWorkerRequests()=>activeRequests.Values.OrderBy(x=>x.Started).Take(32)
        .Select(x=>new Node.Contracts.WorkerStageSample(x.WorkerSlot,DiagnosticStage(x.Stage),x.Row,x.Attempt,Stopwatch.GetElapsedTime(x.Started).TotalMilliseconds,Timeout.TotalMilliseconds)).ToList();
    public IDisposable WithProxy(string proxy)
    {var current=context.Value;return BeginScope(current?.Line??0,current?.Attempt??1,proxy);}
    private ValueTask Observe(string stage,string outcome,string detail,double duration,string failureKind="")
    {
        if(Observer is null)return ValueTask.CompletedTask;
        var current=context.Value;
        var full=SoftwareDiagnostics.Redact(detail,DetailLimit);
        var summary=SoftwareDiagnostics.Redact(detail,SummaryLimit);
        var truncated=full.Length>SummaryLimit;
        var errorId="";
        if(truncated)
        {
            // Two tiers: the trace keeps a short summary plus an id; the full chain goes to the
            // sidecar file. Never present a truncated value as if it were the whole story.
            errorId="E"+Interlocked.Increment(ref nextErrorId).ToString(System.Globalization.CultureInfo.InvariantCulture);
            summary=$"{summary[..Math.Min(summary.Length,SummaryLimit)]} …[{errorId} truncated={full.Length}]";
            DetailSink?.Invoke(errorId,full);
        }
        var observation=new RequestStageObservation(current?.Line??0,current?.Attempt??1,SoftwareDiagnostics.Redact(current?.Proxy,256),stage,outcome,summary,duration,Timeout.TotalSeconds)
            {ErrorId=errorId,Truncated=truncated,FailureKind=failureKind};
        return Observer(observation);
    }
    public ValueTask TraceAsync(string stage,string detail)=>Observe(stage,"Info",detail,0);
    /// <summary>Keeps the original message and the whole inner chain: a bare type name cannot
    /// explain why a proxy or an endpoint failed.</summary>
    /// <summary>The network stack does not expose sub-phases here, so anything not clearly a
    /// budget cancellation or a connect timeout stays "unknown" instead of being guessed.</summary>
    public static string Classify(Exception error)=>error switch
    {
        RequestStageTimeoutException=>"stage_budget",
        OperationCanceledException=>"user_cancel",
        SocketException socket when socket.SocketErrorCode==SocketError.TimedOut=>"connect_timeout",
        HttpRequestException http when http.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ProxyTunnelError=>"connect_timeout",
        HttpRequestException=>"http",
        _=>"exception"
    };
    public static string SafeReason(Exception error)=>error switch
    {
        RequestStageTimeoutException stage=>$"阶段超时；预算{stage.Timeout.TotalSeconds:0.###}秒"+(stage.InnerException is null?"":" -> "+SafeReason(stage.InnerException)),
        OperationCanceledException=>"请求取消或超出阶段预算",
        SocketException socket=>$"Socket/{socket.SocketErrorCode}: {socket.Message}",
        HttpRequestException http=>"HTTP/"+http.HttpRequestError+(http.StatusCode is { } status?"/"+(int)status:"")+": "+(http.Message.Length>0?http.Message:"-")+(http.InnerException is null?"":" -> "+SafeReason(http.InnerException)),
        InvalidOperationException invalid=>invalid.Message+(invalid.InnerException is null?"":" -> "+SafeReason(invalid.InnerException)),
        InvalidDataException data=>"数据/SOCKS: "+data.Message+(data.InnerException is null?"":" -> "+SafeReason(data.InnerException)),
        IOException io=>"IO: "+io.Message+(io.InnerException is null?"":" -> "+SafeReason(io.InnerException)),
        _=>error.GetType().Name+": "+error.Message
    };
    public async Task<T> RunAsync<T>(string stage,Func<CancellationToken,Task<T>> request,CancellationToken token,string tokenKind="stage_budget")
    {
        // tokenKind labels a cancellation that came from the caller's own token: "user_cancel" for the
        // task token, "endpoint_slice" when a caller handed us a short per-endpoint budget. Without it
        // such a cancel was reported as a user stop, which misleads every later analysis.
        token.ThrowIfCancellationRequested();using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);budget.CancelAfter(Timeout);
        var timer=Stopwatch.StartNew();var outcome="Success";var detail="请求完成";var failureKind="";Exception? failure=null;
        var requestId=Interlocked.Increment(ref nextRequest);
        var row=context.Value?.Line??0;
        activeRequests[requestId]=(row,context.Value?.Attempt??1,stage,Stopwatch.GetTimestamp(),context.Value?.WorkerSlot??-1);NotifyProgress(row);
        Interlocked.Increment(ref requestsStarted);
        try{ActivityChanged?.Invoke(stage,1);}catch{}
        try{var result=await request(budget.Token);budget.Token.ThrowIfCancellationRequested();return result;}
        catch(OperationCanceledException error)when(!token.IsCancellationRequested&&budget.IsCancellationRequested)
        {outcome="Timeout";failureKind="stage_budget";detail=$"本请求阶段超过{Timeout.TotalSeconds:0.###}秒；不是整个任务超时";failure=error;throw new RequestStageTimeoutException(stage,Timeout,error);}
        catch(Exception error)
        {
            failure=error;
            outcome=token.IsCancellationRequested?"Cancelled":"Failed";
            failureKind=token.IsCancellationRequested?tokenKind:Classify(error);
            detail=SafeReason(error);
            throw;
        }
        finally
        {
            NotifyProgress(row); // Close the completion/removal race before releasing the active marker.
            activeRequests.TryRemove(requestId,out _);
            if(outcome=="Timeout")Interlocked.Increment(ref requestsTimedOut);
            else if(outcome=="Cancelled")Interlocked.Increment(ref requestsCancelled);
            else if(outcome=="Failed")Interlocked.Increment(ref requestsFailed);
            Interlocked.Increment(ref requestsEnded);
            try{ActivityChanged?.Invoke(stage,-1);}catch{}
            try{await Observe(stage,outcome,detail,timer.Elapsed.TotalMilliseconds,failureKind);}
            catch when(failure is not null){ } // Preserve the request's original failure; trace writer failure is drained separately.
        }
    }
    public Task RunAsync(string stage,Func<CancellationToken,Task> request,CancellationToken token,string tokenKind="stage_budget")
        =>RunAsync(stage,async ct=>{await request(ct);return true;},token,tokenKind);
}
