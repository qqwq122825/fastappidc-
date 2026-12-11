using System.Diagnostics;
using System.Runtime.CompilerServices;
using Node.Engine.Verification;

namespace Node.Engine.Apple;

/// <summary>Physical persistent slots are exclusive; a worker number is never a device identity.</summary>
public sealed class AppleDeviceRegistrar : IDeviceRegistrar, IDeviceInventorySource
{
    private readonly AppleAnisetteClient anisette;
    private readonly object sync=new();
    private readonly object loadSync=new();
    private readonly Dictionary<string,bool> known=new(StringComparer.Ordinal);
    private readonly Queue<string> cached=new();
    private readonly HashSet<string> owned=new(StringComparer.Ordinal);
    private readonly HashSet<string> retiredSlots=new(StringComparer.Ordinal);
    // A retry may keep ONLY this worker's own newly provisioned, unused identity.
    // Weak scope keys avoid retaining completed task/attempt objects forever.
    private readonly ConditionalWeakTable<object,FreshPreparation> freshPreparations=new();
    private sealed class FreshPreparation{public string? Slot,DeviceId;public bool Accepted;}
    private static object FreshKey(DeviceRegistrationRequest request)=>request.FreshPreparationScope??request;
    private readonly HashSet<(string Owner,string Task,int Worker)> pending=[];
    private int nextSlot,registering,preparingHeaders;
    private bool loaded;
    public AppleDeviceRegistrar(AppleAnisetteClient anisette)=>this.anisette=anisette??throw new ArgumentNullException(nameof(anisette));
    private void LoadSlots()
    {
        if(Volatile.Read(ref loaded))return;
        lock(loadSync)
        {
            if(loaded)return;
            var pending=anisette.Store.Lifetimes.Pending();var retired=new HashSet<string>(StringComparer.Ordinal);
            foreach(var item in pending)
            {
                retired.Add(item.Slot);
                try{anisette.Store.Delete(item.Slot);item.MarkDeletedAsync(CancellationToken.None).GetAwaiter().GetResult();retired.Remove(item.Slot);}
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException){}
            }
            var slots=anisette.Store.InventorySlots();
            foreach(var item in slots)if(!item.Provisioned&&!retired.Contains(item.Slot))try{anisette.Store.Delete(item.Slot);}catch(Exception error)when(error is IOException or UnauthorizedAccessException){}
            lock(sync)
            {
                foreach(var slot in retired)retiredSlots.Add(slot);
                foreach(var item in slots)if(item.Provisioned&&!retired.Contains(item.Slot)){known[item.Slot]=true;cached.Enqueue(item.Slot);}
                Volatile.Write(ref loaded,true);
            }
        }
    }
    private string Reserve(DeviceRegistrationRequest request)
    {
        LoadSlots();var key=(request.Owner,request.TaskId,request.WorkerSlot);
        lock(sync)
        {
            QuarantinePending();if(!pending.Add(key))throw new InvalidOperationException("Worker is already preparing a device.");
            string? slot=null;
            var preparation=request.ForceNewIdentity?freshPreparations.GetValue(FreshKey(request),_=>new FreshPreparation()):null;
            if(preparation is {Accepted:false,Slot:{} ownSlot,DeviceId:{} ownId}&&
               known.GetValueOrDefault(ownSlot)&&!owned.Contains(ownSlot)&&!retiredSlots.Contains(ownSlot)&&anisette.Store.Lifetimes.IsUnused(ownId))
            {
                slot=ownSlot;
                // Remove only stale queue references to this new preparation, not
                // any original identities. Failed header retries do not grow the queue.
                var count=cached.Count;for(var i=0;i<count;i++){var entry=cached.Dequeue();if(entry!=ownSlot)cached.Enqueue(entry);}
            }
            if(!request.ForceNewIdentity)
                while(cached.TryDequeue(out var candidate))if(known.GetValueOrDefault(candidate)&&!owned.Contains(candidate)&&!retiredSlots.Contains(candidate)){slot=candidate;break;}
            if(slot is null){do slot=AppleDeviceStateStore.SlotName(nextSlot++);while(known.ContainsKey(slot)||owned.Contains(slot)||retiredSlots.Contains(slot));known[slot]=false;}
            if(preparation is not null){preparation.Slot=slot;preparation.Accepted=false;}
            owned.Add(slot);return slot;
        }
    }
    private void ReturnSlot(string slot)
    {
        var delete=false;
        lock(sync)
        {
            if(!owned.Remove(slot))return;
            if(known.TryGetValue(slot,out var ready))
            {
                if(ready&&!retiredSlots.Contains(slot))cached.Enqueue(slot);
                else{known.Remove(slot);delete=true;}
            }
        }
        if(delete)try{anisette.Store.Delete(slot);}catch(Exception error)when(error is IOException or UnauthorizedAccessException){}
    }
    private void QuarantinePending()
    {
        foreach(var item in anisette.Store.Lifetimes.Pending())
        {retiredSlots.Add(item.Slot);known.Remove(item.Slot);owned.Remove(item.Slot);}
    }
    public DeviceInventorySnapshot Inventory()
    {
        LoadSlots();lock(sync){QuarantinePending();return new(known.Values.Count(value=>value),known.Values.Count(value=>!value),registering,anisette.HeaderActive){WaitingRegistration=0,WaitingHeaders=0,InitialHeaders=preparingHeaders,PendingDeletion=retiredSlots.Count};}
    }
    public async Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);token.ThrowIfCancellationRequested();
        var key=(request.Owner,request.TaskId,request.WorkerSlot);var slot=Reserve(request);var phase=0;var accepted=false;AppleDeviceIdentity? identity=null;
        try
        {
            identity=anisette.Store.LoadOrCreate(slot);var newDevice=identity.AdiPb is null;
            if(request.ForceNewIdentity)lock(sync)freshPreparations.GetValue(FreshKey(request),_=>new FreshPreparation()).DeviceId=identity.DeviceId;
            if(newDevice)
            {
                lock(sync){known[slot]=false;registering++;phase=1;}
                if(request.Stages is not null)await request.Stages.TraceAsync("设备注册/任务线程请求","由当前任务线程直接注册设备");
            }
            else lock(sync){known[slot]=true;preparingHeaders++;phase=2;}
            // A queued registration must obtain a fresh route only when it can actually run.
            var address=request.FreshProxy is null?request.ProxyAddress:await request.FreshProxy(token).ConfigureAwait(false);
            using var traceScope=request.Stages?.WithProxy(address);
            void Provisioned()
            {
                lock(sync){known[slot]=true;if(phase==1){registering--;preparingHeaders++;phase=2;}}
            }
            // 网关模式：注册链路走代理（RouteFactory 带凭据与会话）；公共头仍按开关，默认直连。
            AppleProxyRoute? ProvisionRoute()
            {
                if(!request.ProvisionThroughProxy&&!request.PublicHeadersThroughProxy)return null;
                var gateway=anisette.Settings.Gateway;
                // 网关模式：设备注册用独立的一条粘性会话（d<slot>），与账号验证互不影响。
                if(gateway is not null&&gateway.Matches(address))return gateway.RouteForSession("d"+request.WorkerSlot.ToString("x"));
                return AppleProxyRoute.Parse(address);
            }
            var route=ProvisionRoute();
            var headerRoute=request.PublicHeadersThroughProxy?ProvisionRoute():null;
            // The switch is all-or-nothing: checked means provisioning AND public headers travel on
            // the exit; unchecked (default) means both go direct and only verification uses the exit.
            var headersTransport=headerRoute is null?null:request.Transport?.Anisette(address);
            var provisioningTransport=route is null||identity.AdiPb is not null?null:request.Transport?.Apple(address);
            var headers=await anisette.GetHeadersAsync(slot,identity,headerRoute,token,request.Stages,Provisioned,headersTransport,provisioningTransport).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var lifetime=await anisette.Store.Lifetimes.ForAsync(slot,identity.DeviceId,token).ConfigureAwait(false);accepted=true;
            if(request.ForceNewIdentity)lock(sync)freshPreparations.GetValue(FreshKey(request),_=>new FreshPreparation()).Accepted=true;
            return new RegisteredDevice(identity.DeviceId,DateTimeOffset.UtcNow,
                new AppleDeviceContext(slot,identity.Profile,headers,Stopwatch.GetTimestamp(),address,request.PublicHeadersThroughProxy,request.PublicHeaderReuse),
                identity.Profile.Model,AppleDeviceProfile.OperatingSystemVersion){Lifetime=lifetime};
        }
        finally
        {
            lock(sync){if(phase==1)registering--;if(phase==2)preparingHeaders--;pending.Remove(key);}
            // A failed header request must not erase a successfully provisioned identity.
            if(!accepted)
            {
                // Stop/EOF can arrive during public-header preparation AFTER the
                // physical identity was provisioned. Preserve it at zero extra uses,
                // then return ownership; never fabricate a ready public-header lease.
                try
                {
                    if(identity?.AdiPb is {Length:>0})await anisette.Store.Lifetimes.ForAsync(slot,identity.DeviceId,CancellationToken.None).ConfigureAwait(false);
                }
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException){ }
                finally{ReturnSlot(slot);}
            }
        }
    }
    public Task RetireAsync(RegisteredDevice device,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();if(device.State is AppleDeviceContext context)ReturnSlot(context.Slot);return Task.CompletedTask;
    }
    public Task RebindProxyAsync(RegisteredDevice device,string address,CancellationToken token)
        =>device.State is AppleDeviceContext context?context.RebindProxyAsync(anisette,address,token):Task.CompletedTask;
    public Task RebindProxyAsync(RegisteredDevice device,string address,RequestStageRunner stages,CancellationToken token,IAccountVerifierTransport? transport=null)
        =>device.State is AppleDeviceContext context?context.RebindProxyAsync(anisette,address,token,stages,transport):Task.CompletedTask;
    public Task MoveProxyAsync(RegisteredDevice device,string address,CancellationToken token)
        =>device.State is AppleDeviceContext context?context.MoveProxyAsync(address,token):Task.CompletedTask;
    public Task MoveProxyAsync(RegisteredDevice device,string address,RequestStageRunner stages,CancellationToken token)
        =>device.State is AppleDeviceContext context?context.MoveProxyAsync(address,token,stages):Task.CompletedTask;
    public async Task DeleteAsync(RegisteredDevice device,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();if(device.State is not AppleDeviceContext context)return;
        lock(sync){retiredSlots.Add(context.Slot);known.Remove(context.Slot);owned.Remove(context.Slot);}
        if(device.Lifetime is {} lifetime)await lifetime.MarkRetiredAsync(token).ConfigureAwait(false);
        anisette.Store.Delete(context.Slot);
        if(device.Lifetime is DeviceLifetimeStore.Handle handle)await handle.MarkDeletedAsync(token).ConfigureAwait(false);
        lock(sync)retiredSlots.Remove(context.Slot);
    }
    // RegisterAsync owns its own reservation/cleanup. Never delete a slot by worker index.
    public Task DiscardRegistrationAsync(DeviceRegistrationRequest request,CancellationToken token)
    {token.ThrowIfCancellationRequested();return Task.CompletedTask;}
}
