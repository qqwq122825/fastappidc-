namespace Node.Engine.Verification;

public sealed class RequestStageTimeoutException(string stage,TimeSpan timeout,Exception cause)
    : TimeoutException($"阶段“{stage}”超时（本阶段限时{timeout.TotalSeconds:0.###}秒）",cause)
{
    public string Stage { get; }=stage;
    public TimeSpan Timeout { get; }=timeout;
}

/// <summary>One fresh budget per independent request; never wrap a whole multi-request workflow.
/// Operations must honor the supplied token. Await their exit before releasing a device.</summary>
public sealed class RequestStageRunner(TimeSpan timeout)
{
    public TimeSpan Timeout { get; }=timeout>TimeSpan.Zero?timeout:throw new ArgumentOutOfRangeException(nameof(timeout));
    public async Task<T> RunAsync<T>(string stage,Func<CancellationToken,Task<T>> request,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(token);budget.CancelAfter(Timeout);
        try{var result=await request(budget.Token);budget.Token.ThrowIfCancellationRequested();return result;}
        catch(OperationCanceledException error)when(!token.IsCancellationRequested&&budget.IsCancellationRequested){throw new RequestStageTimeoutException(stage,Timeout,error);}
    }
    public Task RunAsync(string stage,Func<CancellationToken,Task> request,CancellationToken token)
        =>RunAsync(stage,async ct=>{await request(ct);return true;},token);
}
