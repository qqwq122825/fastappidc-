using System.Buffers.Binary;
using Node.Contracts;
using Node.Engine.Verification;
namespace Node.Engine;
public sealed partial class DataFileWorkspace
{
    private readonly IDeviceRegistrar registrar;
    private readonly IAccountVerifier verifier;
    private readonly Dictionary<string,DevicePool> devicePools=[];
    // Reuse counters already gathered by PublishDevices: never poll Inventory
    // solely for display, and never add a second pool/workspace acquisition.
    public DevicePoolSnapshotCache DevicePoolDisplay {get;}=new();
    public DevicePoolStatus DevicePoolState()
    {
        // Inventory may touch persistent device files/SQLite. Do not hold the
        // workspace-wide lock across it: a slow status poll must not block workers,
        // request-stage transitions, task snapshots, pause or stop.
        DevicePool[] ownedPools;lock(sync)ownedPools=devicePools.Values.ToArray();
        var pools=ownedPools.Select(pool=>pool.Snapshot()).ToArray();var leased=pools.Sum(pool=>pool.Leased);
        if(registrar is IDeviceInventorySource source)
        {
            var inventory=source.Inventory();
            return new(){TotalDevices=inventory.Provisioned,IdleDevices=Math.Max(0,inventory.Provisioned-leased-inventory.InitialHeaders),LeasedDevices=leased+inventory.InitialHeaders,
                RegisteringDevices=inventory.Registering,PreparingHeaders=inventory.PreparingHeaders,IncompleteDevices=inventory.Incomplete,WaitingRegistration=inventory.WaitingRegistration,WaitingHeaders=inventory.WaitingHeaders,PendingDeletion=inventory.PendingDeletion,CleanupFailures=pools.Sum(pool=>pool.CleanupFailures)};
        }
        return new(){TotalDevices=pools.Sum(pool=>pool.Idle+pool.Leased),IdleDevices=pools.Sum(pool=>pool.Idle),LeasedDevices=leased,RegisteringDevices=pools.Sum(pool=>pool.Registering),CleanupFailures=pools.Sum(pool=>pool.CleanupFailures)};
    }
    private DevicePool DevicePoolFor(string owner,int concurrency,int cooldownSeconds)
    {
        lock(sync)
        {
            if(!devicePools.TryGetValue(owner,out var pool))devicePools[owner]=pool=new(registrar);
            try{pool.Configure(concurrency,TimeSpan.FromSeconds(cooldownSeconds));}
            catch(InvalidOperationException)
            {
                // 上一次任务可能留下未归零的 leased/registering。先把旧池的句柄全部还给注册器
                // （否则那些 slot 永远处于 owned 状态，下次只能注册新设备），再重建池。
                var stale=pool;
                pool=new(registrar);devicePools[owner]=pool;
                pool.Configure(concurrency,TimeSpan.FromSeconds(cooldownSeconds));
                _=Task.Run(async()=>{try{await stale.AbandonAsync().ConfigureAwait(false);}catch{}});
            }
            return pool;
        }
    }
    private long identityCountAt;private int identityCount;
    // Identities on disk change only when a device is provisioned or deleted; refresh
    // them at most once per five seconds so the per-second publisher stays cheap.
    private int IdentityCount()
    {
        var now=System.Diagnostics.Stopwatch.GetTimestamp();
        if(identityCountAt!=0&&System.Diagnostics.Stopwatch.GetElapsedTime(identityCountAt,now).TotalSeconds<5)return identityCount;
        try{if(registrar is IDeviceInventorySource source)identityCount=source.Inventory().Provisioned;}catch{/* diagnostics only */}
        identityCountAt=now;return identityCount;
    }
    private void PublishDevices(Job job)
    {
        if(job.Devices is null)return;var pool=job.Devices.Snapshot();var before=job.DeviceBaseline!;
        lock(sync)job.View=job.View with{DeviceIdle=pool.Idle,DeviceLeased=pool.Leased,DeviceRegistering=pool.Registering,DeviceIdentities=IdentityCount(),DevicesRegistered=pool.Registered-before.Registered,DevicesReused=pool.Reused-before.Reused,DevicesRetired=pool.Retired-before.Retired,DeviceUsesStarted=Interlocked.Read(ref job.DeviceUses)};
        DevicePoolDisplay.Publish(new(){TotalDevices=pool.Idle+pool.Leased,IdleDevices=pool.Idle,LeasedDevices=pool.Leased,RegisteringDevices=pool.Registering,CleanupFailures=pool.CleanupFailures});
    }
    private void AttachDeviceIds(string owner,string id,string folder,bool enabled,List<DataFileRow> rows)
    {
        if(!enabled||rows.Count==0)return;var ids=new int[rows.Count];var bytes=new byte[12];using var file=new FileStream(Path.Combine(folder,"devices.idx"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        for(var i=0;i<rows.Count;i++){file.Position=checked((rows[i].LineNumber-1)*12);file.ReadExactly(bytes);ids[i]=BinaryPrimitives.ReadInt32LittleEndian(bytes);rows[i]=rows[i] with{DeviceUsed=BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)),DeviceMaxUses=BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8))};}
        var devices=history.DeviceDetails(owner,id,ids);for(var i=0;i<rows.Count;i++)if(devices.TryGetValue(ids[i],out var device))rows[i]=rows[i] with{DeviceId=device.Id,DeviceModel=device.Model,DeviceOsVersion=device.OsVersion};
    }
}
