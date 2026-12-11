namespace Node.Engine.Verification;

public sealed record DevicePoolSnapshot(int Idle,int Leased,int Registering,long Registered,long Reused,long Retired,long RegistrationFailures,long CleanupFailures);

/// <summary>Owner-scoped, host-lifetime pool. Exclusive sticky worker leases;
/// no account bytes, task replay, disk I/O or UI logic belongs here.</summary>
public sealed class DevicePool
{
    public const int DefaultCooldownMs=3000;
    private readonly IDeviceRegistrar registrar;
    private TimeSpan cooldown;
    public int CooldownMilliseconds=>(int)cooldown.TotalMilliseconds;
    public DevicePool(IDeviceRegistrar registrar,TimeSpan? reuseCooldown=null)
    {
        this.registrar=registrar;cooldown=reuseCooldown??TimeSpan.FromMilliseconds(DefaultCooldownMs);
        if(cooldown<TimeSpan.Zero||cooldown>TimeSpan.FromHours(1))throw new ArgumentOutOfRangeException(nameof(reuseCooldown));
    }
    internal sealed class Entry(RegisteredDevice device,int limit){public RegisteredDevice Device=device;public int Used=device.Lifetime?.Used??0,Limit=limit;public bool Invalid,Delete,InUse,HasCompletedUse;public long CompletedAt;}
    private readonly object sync=new();private readonly Queue<Entry> idle=[];private readonly HashSet<string> ids=[];private readonly HashSet<Entry> live=[];
    private SemaphoreSlim permits=new(1,1);private int capacity=1,leased,registering;private long registered,reused,retired,failed,cleanupFailed;
    private TimeSpan RemainingCooldown(Entry node)=>node.HasCompletedUse?cooldown-System.Diagnostics.Stopwatch.GetElapsedTime(node.CompletedAt):TimeSpan.Zero;
    public void Configure(int slots,TimeSpan? reuseCooldown=null)
    {
        if(slots is <1 or >8192)throw new ArgumentOutOfRangeException(nameof(slots));
        if(reuseCooldown is { } duration&&(duration<TimeSpan.Zero||duration>TimeSpan.FromHours(1)))throw new ArgumentOutOfRangeException(nameof(reuseCooldown));
        lock(sync){if(leased!=0||registering!=0)throw new InvalidOperationException("Pool still in use.");if(reuseCooldown is { } requested)cooldown=requested;permits.Dispose();capacity=slots;permits=new(slots,slots);}
    }
    public DevicePoolSnapshot Snapshot(){lock(sync)return new(idle.Count,leased,registering,registered,reused,retired,failed,cleanupFailed);}
    public async Task<Lease> RentAsync(DeviceRegistrationRequest request,int useLimit,CancellationToken token)
    {
        if(useLimit<1)throw new ArgumentOutOfRangeException(nameof(useLimit));await permits.WaitAsync(token);var transferring=false;
        try
        {
            while(true)
            {
                Entry? old=null;lock(sync)
                {
                    if(!request.ForceNewIdentity&&idle.TryDequeue(out var candidate))
                    {
                        candidate.Limit=useLimit;
                        var compatible=candidate.Device.State is IProxyBoundDevice bound
                            ?bound.PublicHeadersThroughProxy==request.PublicHeadersThroughProxy&&bound.ReuseLimit==request.PublicHeaderReuse
                            :!request.PublicHeadersThroughProxy;
                        if(!candidate.Invalid&&candidate.Used<useLimit&&compatible){leased++;reused++;transferring=true;live.Add(candidate);return new(this,candidate,reused:true);}
                        ids.Remove(candidate.Device.Id);retired++;old=candidate;
                    }
                }
                if(old is null)break;
                if(old.Used>=old.Limit)await DeleteQuietlyAsync(old.Device);else await RetireQuietlyAsync(old.Device);
            }
            lock(sync)registering++;
            RegisteredDevice? created=null;var accepted=false;
            try
            {
                created=await registrar.RegisterAsync(request,token);token.ThrowIfCancellationRequested();
                if(string.IsNullOrWhiteSpace(created.Id)||created.Id.Length>200)throw new InvalidOperationException("Device ID invalid.");
                lock(sync)
                {
                    if(!ids.Add(created.Id)){created=null;throw new InvalidOperationException("Registrar returned an already-live device ID.");}
                    var fresh=new Entry(created,useLimit);
                    registered++;leased++;accepted=true;transferring=true;live.Add(fresh);return new(this,fresh);
                }
            }
            catch
            {
                lock(sync)failed++;
                using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try{await registrar.DiscardRegistrationAsync(request,cleanup.Token).WaitAsync(cleanup.Token);}
                catch{lock(sync)cleanupFailed++;}
                throw;
            }
            finally{lock(sync)registering--;if(created is not null&&!accepted)await RetireQuietlyAsync(created);}
        }
        finally{if(!transferring)permits.Release();}
    }
    private async Task RetireQuietlyAsync(RegisteredDevice device)
    {
        using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try{await registrar.RetireAsync(device,budget.Token).WaitAsync(budget.Token);}
        catch{lock(sync)cleanupFailed++;}
    }
    private async Task DeleteQuietlyAsync(RegisteredDevice device)
    {
        using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        // A durable tombstone prevents resurrection even if all physical retries fail.
        try
        {
            if(device.Lifetime is {} lifetime)await lifetime.MarkRetiredAsync(budget.Token).AsTask().WaitAsync(budget.Token);
            for(var attempt=0;;attempt++)
            {
                try{await registrar.DeleteAsync(device,budget.Token).WaitAsync(budget.Token);return;}
                catch when(attempt<2&&!budget.IsCancellationRequested){await Task.Delay(50*(attempt+1),budget.Token);}
            }
        }
        catch{lock(sync)cleanupFailed++;}
    }
    /// <summary>A pool left with outstanding leases is abandoned instead of dropped: every
    /// idle and live device is retired back to the registrar, so the next task reuses the
    /// same identities instead of provisioning new slots.</summary>
    public async Task AbandonAsync()
    {
        List<RegisteredDevice> removed=[];
        lock(sync)
        {
            while(idle.TryDequeue(out var idled)){ids.Remove(idled.Device.Id);retired++;removed.Add(idled.Device);}
            foreach(var node in live.ToArray()){node.InUse=false;node.Invalid=true;ids.Remove(node.Device.Id);retired++;removed.Add(node.Device);}
            live.Clear();leased=0;registering=0;
        }
        foreach(var device in removed)await RetireQuietlyAsync(device);
    }
    public async Task ClearIdleAsync()
    {
        List<RegisteredDevice> removed=[];lock(sync){if(leased!=0||registering!=0)throw new InvalidOperationException("Devices busy.");while(idle.TryDequeue(out var node)){ids.Remove(node.Device.Id);retired++;removed.Add(node.Device);}}
        foreach(var device in removed)await RetireQuietlyAsync(device);
    }
    public async Task DeleteIdleAsync()
    {
        List<RegisteredDevice> removed=[];lock(sync){if(leased!=0||registering!=0)throw new InvalidOperationException("Devices busy.");while(idle.TryDequeue(out var node)){ids.Remove(node.Device.Id);retired++;removed.Add(node.Device);}}
        foreach(var device in removed)await DeleteQuietlyAsync(device);
    }
    public sealed class Lease : IAsyncDisposable
    {
        private DevicePool? pool;private readonly Entry node;
        internal Lease(DevicePool pool,Entry node,bool reused=false){this.pool=pool;this.node=node;Reused=reused;}
        /// <summary>True when the pool handed back an idle device instead of registering one.</summary>
        public bool Reused{get;}
        public RegisteredDevice Device=>node.Device;
        public int Used{get{var owner=pool??throw new ObjectDisposedException(nameof(Lease));lock(owner.sync)return node.Used;}}
        public bool CanUse{get{var owner=pool;if(owner is null)return false;lock(owner.sync)return !node.Invalid&&node.Used<node.Limit;}}
        // Wait before consuming the next account or acquiring a proxy. No worker thread is blocked.
        public async Task WaitUntilReadyAsync(CancellationToken token,bool retry=false)
        {
            while(true)
            {
                token.ThrowIfCancellationRequested();var owner=pool??throw new ObjectDisposedException(nameof(Lease));TimeSpan remaining;
                lock(owner.sync){if(node.Invalid||(!retry&&node.Used>=node.Limit)||(retry&&node.Used==0)||node.InUse)throw new InvalidOperationException("Device unavailable.");remaining=owner.RemainingCooldown(node);}
                if(remaining<=TimeSpan.Zero)return;
                await Task.Delay(remaining<TimeSpan.FromMilliseconds(1)?TimeSpan.FromMilliseconds(1):remaining,token);
            }
        }
        // A logical account consumes one use; only that account's retries may continue
        // on its last-use lease. Invalid/busy/cooling leases remain unavailable.
        public int BeginUse(bool retry=false)=>BeginUseAsync(CancellationToken.None,retry).AsTask().GetAwaiter().GetResult();
        public async ValueTask<int> BeginUseAsync(CancellationToken token,bool retry=false)
        {
            token.ThrowIfCancellationRequested();var owner=pool??throw new ObjectDisposedException(nameof(Lease));
            lock(owner.sync)
            {
                if(node.Invalid||(!retry&&node.Used>=node.Limit)||(retry&&node.Used==0)||node.InUse||owner.RemainingCooldown(node)>TimeSpan.Zero)throw new InvalidOperationException("Device exhausted, busy or cooling down.");
                node.InUse=true;
            }
            try
            {
                // Ordinary retries are RAM-only and do not reserve another use.
                var used=retry?node.Used:node.Device.Lifetime is {} lifetime?await lifetime.ConsumeAsync(node.Limit,token).ConfigureAwait(false):checked(node.Used+1);
                lock(owner.sync)node.Used=used;return used;
            }
            catch{lock(owner.sync){node.InUse=false;node.Used=node.Device.Lifetime?.Used??node.Used;}throw;}
        }
        // Call in the verifier's finally, including failed/cancelled attempts; never start at request launch.
        public void CompleteUse(){var owner=pool??throw new ObjectDisposedException(nameof(Lease));lock(owner.sync){if(!node.InUse)return;node.InUse=false;node.CompletedAt=System.Diagnostics.Stopwatch.GetTimestamp();node.HasCompletedUse=true;}}
        public void Invalidate(){var owner=pool;if(owner is not null)lock(owner.sync)node.Invalid=true;}
        public void Delete(){var owner=pool;if(owner is not null)lock(owner.sync){node.Invalid=true;node.Delete=true;}}
        public async ValueTask DisposeAsync()
        {
            var owner=pool;if(owner is null)return;var discard=false;
            lock(owner.sync)
            {
                if(pool is null)return;if(node.InUse)throw new InvalidOperationException("Verifier must finish before device return.");
                pool=null;discard=node.Invalid||node.Used>=node.Limit;owner.live.Remove(node);
            }
            if(!discard&&node.Device.Lifetime is {} lifetime)
            {
                try{await lifetime.CheckpointAsync(CancellationToken.None).ConfigureAwait(false);}
                catch{lock(owner.sync)owner.cleanupFailed++;discard=true;}
            }
            lock(owner.sync)
            {
                owner.leased--;discard|=owner.idle.Count>=owner.capacity;node.HasCompletedUse=false;
                if(discard){owner.ids.Remove(node.Device.Id);owner.retired++;}else owner.idle.Enqueue(node);
            }
            owner.permits.Release();if(discard){if(node.Delete||node.Used>=node.Limit)await owner.DeleteQuietlyAsync(node.Device);else await owner.RetireQuietlyAsync(node.Device);}
        }
    }
}
