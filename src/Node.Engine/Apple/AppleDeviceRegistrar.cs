using System.Diagnostics;
using Node.Engine.Verification;

namespace Node.Engine.Apple;

/// <summary>Physical persistent slots are exclusive; a worker number is never a device identity.</summary>
public sealed class AppleDeviceRegistrar : IDeviceRegistrar, IDeviceInventorySource, IDevicePreparationControl
{
    private readonly AppleAnisetteClient anisette;
    private readonly object sync=new();
    private readonly Dictionary<string,bool> known=new(StringComparer.Ordinal);
    private readonly Queue<string> cached=new(),incomplete=new();
    private readonly HashSet<string> owned=new(StringComparer.Ordinal);
    private readonly HashSet<(string Owner,string Task,int Worker)> pending=[];
    private int nextSlot,registering,preparingHeaders;
    private bool loaded;
    private SemaphoreSlim registrationPermits=new(16,16);
    private int waitingRegistration;
    public void ConfigurePreparation(int registrationConcurrency,int headerConcurrency)
    {
        if(registrationConcurrency is <1 or >256)throw new ArgumentOutOfRangeException(nameof(registrationConcurrency));
        lock(sync)
        {
            if(pending.Count!=0)throw new InvalidOperationException("Device preparation is still active.");
            registrationPermits.Dispose();registrationPermits=new(registrationConcurrency,registrationConcurrency);
            anisette.ConfigureHeaderConcurrency(headerConcurrency);
        }
    }
    public AppleDeviceRegistrar(AppleAnisetteClient anisette)=>this.anisette=anisette??throw new ArgumentNullException(nameof(anisette));
    private void LoadSlots()
    {
        if(loaded)return;
        foreach(var item in anisette.Store.InventorySlots())
        {known[item.Slot]=item.Provisioned;if(item.Provisioned)cached.Enqueue(item.Slot);else incomplete.Enqueue(item.Slot);}
        loaded=true;
    }
    private string Reserve((string Owner,string Task,int Worker) key)
    {
        lock(sync)
        {
            LoadSlots();if(!pending.Add(key))throw new InvalidOperationException("Worker is already preparing a device.");
            string? slot=null;
            while(cached.TryDequeue(out var candidate))if(known.GetValueOrDefault(candidate)&&!owned.Contains(candidate)){slot=candidate;break;}
            if(slot is null)while(incomplete.TryDequeue(out var candidate))if(known.ContainsKey(candidate)&&!owned.Contains(candidate)){slot=candidate;break;}
            if(slot is null){do slot=AppleDeviceStateStore.SlotName(nextSlot++);while(known.ContainsKey(slot)||owned.Contains(slot));known[slot]=false;}
            owned.Add(slot);return slot;
        }
    }
    private void ReturnSlot(string slot)
    {
        lock(sync)
        {
            if(!owned.Remove(slot))return;
            if(known.TryGetValue(slot,out var ready)){if(ready)cached.Enqueue(slot);else incomplete.Enqueue(slot);}
        }
    }
    public DeviceInventorySnapshot Inventory()
    {
        lock(sync){LoadSlots();return new(known.Values.Count(value=>value),known.Values.Count(value=>!value),registering,anisette.HeaderActive){WaitingRegistration=waitingRegistration,WaitingHeaders=anisette.HeaderWaiting,InitialHeaders=preparingHeaders};}
    }
    public async Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);token.ThrowIfCancellationRequested();
        var key=(request.Owner,request.TaskId,request.WorkerSlot);var slot=Reserve(key);var phase=0;var accepted=false;var registrationPermit=false;
        try
        {
            var identity=anisette.Store.LoadOrCreate(slot);var newDevice=identity.AdiPb is null;
            if(newDevice)
            {
                lock(sync){known[slot]=false;waitingRegistration++;phase=3;}
                try{if(request.Stages is not null)await request.Stages.TraceAsync("设备注册/等待并发名额","只等待注册资源，不消耗账号行");await registrationPermits.WaitAsync(token).ConfigureAwait(false);registrationPermit=true;}
                finally{lock(sync){waitingRegistration--;phase=0;}}
                lock(sync){registering++;phase=1;}
            }
            else lock(sync){known[slot]=true;preparingHeaders++;phase=2;}
            // A queued registration must obtain a fresh route only when it can actually run.
            var address=request.FreshProxy is null?request.ProxyAddress:await request.FreshProxy(token).ConfigureAwait(false);
            using var traceScope=request.Stages?.WithProxy(address);
            void Provisioned()
            {
                lock(sync){known[slot]=true;if(phase==1){registering--;preparingHeaders++;phase=2;}}
                if(registrationPermit){registrationPermit=false;registrationPermits.Release();}
            }
            var route=request.PublicHeadersThroughProxy?AppleProxyRoute.Parse(address):null;
            var headers=await anisette.GetHeadersAsync(slot,identity,route,token,request.Stages,Provisioned).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();accepted=true;
            return new RegisteredDevice(identity.DeviceId,DateTimeOffset.UtcNow,
                new AppleDeviceContext(slot,identity.Profile,headers,Stopwatch.GetTimestamp(),address,request.PublicHeadersThroughProxy,request.PublicHeaderReuse),
                identity.Profile.Model,AppleDeviceProfile.OperatingSystemVersion);
        }
        finally
        {
            lock(sync){if(phase==1)registering--;if(phase==2)preparingHeaders--;pending.Remove(key);}
            // A failed header request must not erase a successfully provisioned identity.
            if(registrationPermit)registrationPermits.Release();
            if(!accepted)ReturnSlot(slot);
        }
    }
    public Task RetireAsync(RegisteredDevice device,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();if(device.State is AppleDeviceContext context)ReturnSlot(context.Slot);return Task.CompletedTask;
    }
    public Task RebindProxyAsync(RegisteredDevice device,string address,CancellationToken token)
        =>device.State is AppleDeviceContext context?context.RebindProxyAsync(anisette,address,token):Task.CompletedTask;
    public Task RebindProxyAsync(RegisteredDevice device,string address,RequestStageRunner stages,CancellationToken token)
        =>device.State is AppleDeviceContext context?context.RebindProxyAsync(anisette,address,token,stages):Task.CompletedTask;
    public Task DeleteAsync(RegisteredDevice device,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();if(device.State is AppleDeviceContext context)
        {
            lock(sync){anisette.Store.Delete(context.Slot);known.Remove(context.Slot);owned.Remove(context.Slot);}
        }
        return Task.CompletedTask;
    }
    // RegisterAsync owns its own reservation/cleanup. Never delete a slot by worker index.
    public Task DiscardRegistrationAsync(DeviceRegistrationRequest request,CancellationToken token)
    {token.ThrowIfCancellationRequested();return Task.CompletedTask;}
}
