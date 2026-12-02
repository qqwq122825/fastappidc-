using System.Diagnostics;
using Node.Contracts;
namespace Node.Probes;

/// <summary>Manual one-shot check. No task/device/account side effects and no direct fallback.</summary>
public sealed class ProxyConnectivityService
{
    public static string SingleProxyUrl(string source)
    {
        var uri=new UriBuilder(ProxyPoolService.ValidateSource(source));
        var query=uri.Query.TrimStart('?').Split('&',StringSplitOptions.RemoveEmptyEntries)
            .Where(part=>!Uri.UnescapeDataString(part.Split('=')[0]).Equals("num",StringComparison.OrdinalIgnoreCase));
        uri.Query=string.Join('&',query.Append("num=1"));return uri.Uri.AbsoluteUri;
    }
    public async Task<ProxyConnectivityResult> TestAsync(ProxyApiSettings settings,CancellationToken token,
        Func<ProxyPoolImportRequest,CancellationToken,Task<ProxyPoolImportResult>>? import=null,
        Func<ProbeRequest,GoogleProbeExecutor>? executor=null)
    {
        var steps=new List<ProxyConnectivityStep>();var timer=Stopwatch.StartNew();
        using var own=import is null?new ProxyPoolService():null;
        import??=(request,ct)=>own!.ImportAsync(request,ct);
        var batch=await import(new(){SourceUrl=SingleProxyUrl(settings.SourceUrl),ProxyKind=ProxyKind.Socks5},token);
        steps.Add(new("提取1个代理",batch.Outcome,timer.Elapsed.TotalMilliseconds,batch.Message));
        if(batch.Outcome!="Imported"||batch.LatestNodes.Count==0)
            return new(){Outcome=batch.Outcome,Message=batch.Message+(batch.RequiredIp.Length>0?" 白名单出口："+batch.RequiredIp:""),Steps=steps};
        var address=batch.LatestNodes[0].Address;
        using var probe=(executor??(request=>new GoogleProbeExecutor(request)))(new(){Count=1,Concurrency=1,ProxyKind=ProxyKind.Socks5,ProxyAddress=address,TimeoutSeconds=settings.TimeoutSeconds,RetryCount=0,CheckExitIp=true});
        timer.Restart();var google=await probe.ExecuteAsync(1,token);
        steps.Add(new("Google",google.Outcome,timer.Elapsed.TotalMilliseconds,google.StatusCode is { } status?"HTTP "+status+(google.Error.Length>0?"；"+google.Error:""):google.Error));
        var exit="";var exitOutcome="Success";timer.Restart();
        try{exit=await probe.ReadExitIpAsync(token);steps.Add(new("出口IP","Success",timer.Elapsed.TotalMilliseconds,exit));}
        catch(OperationCanceledException)when(token.IsCancellationRequested){throw;}
        catch(Exception error)when(error is not OutOfMemoryException)
        {exitOutcome="Failed";steps.Add(new("出口IP","Failed",timer.Elapsed.TotalMilliseconds,GoogleProbeExecutor.DescribeFailure(error)));}
        var success=google.Outcome=="Success"&&exitOutcome=="Success";
        return new(){Outcome=success?"Success":"Failed",ProxyAddress=address,GoogleStatus=google.StatusCode,GoogleOutcome=google.Outcome,ExitIp=exit,ExitOutcome=exitOutcome,Steps=steps,
            Message=success?"单代理连接测试通过；未启动账号验证。":"单代理连接测试未完全通过；请查看Google与出口IP各阶段结果。"};
    }
}
