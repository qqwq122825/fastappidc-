using Node.Contracts;
using Node.Engine.Verification;
namespace Node.Engine;
public sealed partial class DataFileWorkspace
{
    // No workspace/device monitor, OS process enumeration, disk or DB. The
    // active simulation supplies only aggregate counters to the sideband thread.
    public StallWorkSnapshot CaptureSidebandSnapshot(string taskId)
        =>Volatile.Read(ref sidebandCapture)?.Invoke(taskId)??new(){WorkspaceLock=workspaceLock.Capture()};
    // No disk/DB access, no device-pool lock, and NEVER wait on the workspace lock.
    // A busy lock is itself evidence; blocking here would conceal the stall.
    public StallWorkSnapshot CaptureStallSnapshot(string owner,string id)
    {
        if(!Monitor.TryEnter(sync))return new(){Availability="WorkspaceLockBusy",WorkspaceLock=workspaceLock.Capture()};
        var observed=workspaceLock.ObserveAcquired(sync,"CaptureStallSnapshot");
        RequestStageRunner? stages;Func<int?>? resultQueue;StallWorkSnapshot snapshot;
        try
        {
            if(!jobs.TryGetValue(owner+":"+id,out var job))return new();
            stages=job.RequestStages;resultQueue=job.StallResultQueueCount;
            var v=job.View;
            var counters=v.State=="Running"?job.StallCounters?.Invoke():null;
            snapshot=new()
            {
                WorkspaceLock=workspaceLock.Capture(),OrderedCommit=job.StallOrderedCounters?.Invoke(),
                Availability="Available",State=job.Finalizing?"Saving":v.State,Paused=v.Paused,Stopping=v.Stopping,
                RowsRead=counters?.Read??v.RowsRead??0,RowsClaimed=job.StallDequeued?.Invoke()??v.RowsClaimed,RowsFinished=counters?.Finished??v.RowsFinished,RowsCommitted=v.RowsCommitted,
                ResultsAwaitingCommit=Math.Max(0,(counters?.Finished??v.RowsFinished)-v.RowsCommitted),InFlight=counters?.InFlight??v.InFlight,Concurrency=v.Concurrency,
                DeviceIdle=v.DeviceIdle,DeviceLeased=v.DeviceLeased,DeviceRegistering=v.DeviceRegistering,
                DevicePreparationFailures=v.DevicePreparationFailures,UsesDevices=v.UseDevicePool,
                UsesProxy=v.ProxyFlow,ProxyAvailable=v.ProxyPoolAvailable,ProxyUsable=v.ProxyPoolUsable,
                ProxyCooling=v.ProxyPoolCooling,
                DeferredPending=(int)Math.Clamp(v.DeferredTimeoutsQueued-v.DeferredRetriesCompleted,0,int.MaxValue),
                Requests=new()
            };
        }
        finally{observed.Dispose();}
        // Aggregation is diagnostic-only; it must not hold the business monitor.
        return snapshot with{WorkerRequests=stages?.CaptureWorkerRequests()??[],StageBudgetMs=stages?.Timeout.TotalMilliseconds??0,HeadRequestsRow=snapshot.OrderedCommit?.NextPhysicalRow??0,HeadRequests=stages?.CaptureHeadRequests(snapshot.OrderedCommit?.NextPhysicalRow??0)??[],OutputChannelCount=resultQueue?.Invoke(),ActiveRequests=stages?.CaptureActiveRequests()??[],Requests=stages?.CaptureRequestTotals()??new()};
    }
}
