using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Node.Contracts;

namespace Node.Host;

internal static class StallProbeTimeline
{
    private sealed record Slot(DiagnosticProbeTiming Value,long Received,long? Handler=null);
    private static readonly ConcurrentDictionary<string,Slot> Entries=new();
    private static readonly ConcurrentQueue<string> Order=new();
    internal static void Attach(WebApplication app,string receivePoint="FileEndpointMiddleware")
    {
        var properties=((Microsoft.AspNetCore.Builder.IApplicationBuilder)app).Properties;
        if(properties.ContainsKey("StallProbeTimelineAttached"))return;
        properties["StallProbeTimelineAttached"]=true;
        app.Use(async(context,next)=>
        {
            // Only an explicitly numbered diagnostic request is recorded here.
            if(context.Request.Path=="/diagnostics/stall"&&Guid.TryParseExact(context.Request.Headers["X-Stall-Probe"],"N",out var guid))
            {
                var id=guid.ToString("N");context.Items["StallProbeId"]=id;Receive(id,receivePoint);
                context.Response.OnStarting(()=>{Starting(id,context.Response.StatusCode);return Task.CompletedTask;});
                context.Response.OnCompleted(()=>{Complete(id);return Task.CompletedTask;});
            }
            await next(context);
        });
    }
    internal static void Receive(string id,string receivePoint="InjectedFixture")
    {
        if(!Guid.TryParseExact(id,"N",out _))return;
        var slot=new Slot(new(id,Environment.ProcessId,DateTimeOffset.UtcNow,ReceivePoint:receivePoint),System.Diagnostics.Stopwatch.GetTimestamp());
        if(Entries.TryAdd(id,slot))Order.Enqueue(id);
        while(Order.Count>64&&Order.TryDequeue(out var old))Entries.TryRemove(old,out _);
    }
    internal static void BeginHandler(string id)
    {
        if(Entries.TryGetValue(id,out var old))Entries.TryUpdate(id,old with{Handler=System.Diagnostics.Stopwatch.GetTimestamp(),Value=old.Value with{ServerHandlerStartedUtc=DateTimeOffset.UtcNow,ServerBeforeHandlerMs=System.Diagnostics.Stopwatch.GetElapsedTime(old.Received).TotalMilliseconds}},old);
    }
    internal static DiagnosticProbeTiming? Ready(string id)
    {
        if(!Entries.TryGetValue(id,out var old))return null;
        var updated=old with{Value=old.Value with{ServerReadyUtc=DateTimeOffset.UtcNow,ServerHandlingMs=old.Handler is {} began?System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds:null}};
        Entries.TryUpdate(id,updated,old);return updated.Value;
    }
    internal static void Starting(string id,int status)
    {
        if(Entries.TryGetValue(id,out var old))Entries.TryUpdate(id,old with{Value=old.Value with{ServerResponseStartingUtc=DateTimeOffset.UtcNow,ServerReceiveToResponseStartMs=System.Diagnostics.Stopwatch.GetElapsedTime(old.Received).TotalMilliseconds,ResponseStatus=status}},old);
    }
    internal static void Complete(string id)
    {
        if(Entries.TryGetValue(id,out var old))Entries.TryUpdate(id,old with{Value=old.Value with{ServerResponseCompletedUtc=DateTimeOffset.UtcNow,ServerReceiveToCompletedMs=System.Diagnostics.Stopwatch.GetElapsedTime(old.Received).TotalMilliseconds}},old);
    }
    internal static List<DiagnosticProbeTiming> Snapshot()
        =>Order.ToArray().Select(id=>Entries.TryGetValue(id,out var slot)?slot.Value:null).Where(value=>value is not null&&value.ServerReceivedUtc>DateTimeOffset.UtcNow.AddMinutes(-1)).Select(value=>value!).ToList();
}
