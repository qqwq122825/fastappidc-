using Node.Engine.Verification;
using System.Diagnostics;

namespace Node.Host;
internal static class RequestStagePreview
{
    internal static async Task<object> RunAsync()
    {
        var runner=new RequestStageRunner(TimeSpan.FromMilliseconds(300));var clock=Stopwatch.StartNew();
        for(var i=1;i<=3;i++)await runner.RunAsync("注册/请求"+i,ct=>Task.Delay(180,ct),default);
        var total=clock.Elapsed.TotalMilliseconds;string? timedOut=null;var shortRunner=new RequestStageRunner(TimeSpan.FromMilliseconds(50));
        try{await shortRunner.RunAsync("验证/第二步",ct=>Task.Delay(1000,ct),default);throw new InvalidOperationException("Timeout missing.");}
        catch(RequestStageTimeoutException error){timedOut=error.Stage;}
        var cancelled=false;using(var stop=new CancellationTokenSource(20)){try{await runner.RunAsync("验证/取消",ct=>Task.Delay(1000,ct),stop.Token);}catch(OperationCanceledException){cancelled=true;}}
        return new{perStageBudgetMs=300,stages=3,threeRequestsTotalMs=total,totalMayExceedBudget=total>300,timedOutStage=timedOut,parentCancellationIsNotTimeout=cancelled,externalRequests=0};
    }
}
