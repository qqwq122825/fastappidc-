using System.Diagnostics;
using System.Net.Sockets;
namespace Node.Engine.Verification;

public sealed class RequestStageTimeoutException(string stage,TimeSpan timeout,Exception cause)
    : TimeoutException($"阶段“{stage}”超时（本阶段限时{timeout.TotalSeconds:0.###}秒）",cause)
{
    public string Stage {get;}=stage;
    public TimeSpan Timeout {get;}=timeout;
}
public sealed record RequestStageObservation(long LineNumber,int Attempt,string ProxyAddress,string Stage,string Outcome,string Detail,double DurationMs,double TimeoutSeconds);

/// <summary>Fresh budget per request, with execution-context-local route/row attribution.</summary>
public sealed class RequestStageRunner(TimeSpan timeout)
{
    public TimeSpan Timeout {get;}=timeout>TimeSpan.Zero?timeout:throw new ArgumentOutOfRangeException(nameof(timeout));
    private sealed record Context(long Line,int Attempt,string Proxy);
    private readonly AsyncLocal<Context?> context=new();
    public Func<RequestStageObservation,ValueTask>? Observer {get;set;}
    public Action<string,int>? ActivityChanged {get;set;}
    private sealed class Scope(RequestStageRunner owner,Context? previous):IDisposable
    {public void Dispose()=>owner.context.Value=previous;}
    public IDisposable BeginScope(long line,int attempt,string proxy)
    {var previous=context.Value;context.Value=new(line,attempt,proxy);return new Scope(this,previous);}
    public IDisposable WithProxy(string proxy)
    {var current=context.Value;return BeginScope(current?.Line??0,current?.Attempt??1,proxy);}
    private ValueTask Observe(string stage,string outcome,string detail,double duration)
    {
        if(Observer is null)return ValueTask.CompletedTask;var current=context.Value;
        return Observer(new(current?.Line??0,current?.Attempt??1,SoftwareDiagnostics.Redact(current?.Proxy,256),stage,outcome,SoftwareDiagnostics.Redact(detail,512),duration,Timeout.TotalSeconds));
    }
    public ValueTask TraceAsync(string stage,string detail)=>Observe(stage,"Info",detail,0);
    public static string SafeReason(Exception error)=>error switch
    {
        RequestStageTimeoutException stage=>$"阶段超时；预算{stage.Timeout.TotalSeconds:0.###}秒",
        OperationCanceledException=>"请求取消或超出阶段预算",
        SocketException socket=>"Socket/"+socket.SocketErrorCode,
        HttpRequestException http=>"HTTP/"+http.HttpRequestError+(http.StatusCode is { } status?"/"+(int)status:"")+(http.InnerException is null?"":" -> "+SafeReason(http.InnerException)),
        InvalidOperationException invalid when invalid.InnerException is not null=>invalid.Message+" -> "+SafeReason(invalid.InnerException),
        InvalidDataException=>"响应数据或SOCKS协议格式无效",
        IOException io=>"网络/文件IO失败"+(io.InnerException is null?"":" -> "+SafeReason(io.InnerException)),
        _=>error.GetType().Name
    };
    public async Task<T> RunAsync<T>(string stage,Func<CancellationToken,Task<T>> request,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);budget.CancelAfter(Timeout);
        var timer=Stopwatch.StartNew();var outcome="Success";var detail="请求完成";Exception? failure=null;
        try{ActivityChanged?.Invoke(stage,1);}catch{}
        try{var result=await request(budget.Token);budget.Token.ThrowIfCancellationRequested();return result;}
        catch(OperationCanceledException error)when(!token.IsCancellationRequested&&budget.IsCancellationRequested)
        {outcome="Timeout";detail=$"本请求阶段超过{Timeout.TotalSeconds:0.###}秒；不是整个任务超时";failure=error;throw new RequestStageTimeoutException(stage,Timeout,error);}
        catch(Exception error){failure=error;outcome=token.IsCancellationRequested?"Cancelled":"Failed";detail=SafeReason(error);throw;}
        finally
        {
            try{ActivityChanged?.Invoke(stage,-1);}catch{}
            try{await Observe(stage,outcome,detail,timer.Elapsed.TotalMilliseconds);}
            catch when(failure is not null){ } // Preserve the request's original failure; trace writer failure is drained separately.
        }
    }
    public Task RunAsync(string stage,Func<CancellationToken,Task> request,CancellationToken token)
        =>RunAsync(stage,async ct=>{await request(ct);return true;},token);
}
