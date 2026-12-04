namespace Node.Engine;

public sealed record LiveProxyEntry(string Address,int CatalogId);
public sealed record LiveProxyPoolView(int Target,int Available,int Cooling,int Expired,int Evicted,int Refills,string State,string Error);

/// <summary>Bounded least-used shared leases. No exclusive-IP cap on async concurrency.</summary>
public sealed class ExpiringProxyPool
{
    internal sealed class Entry
    {
        public required LiveProxyEntry Value;public long Expires,Order,RetryAfter;public int InUse;public bool Failed;
    }
    private readonly object sync=new();private readonly TimeProvider clock;private readonly long ttl,lead,retryDelay;
    private readonly Dictionary<string,Entry> entries=new(StringComparer.Ordinal);
    private readonly Dictionary<string,long> quarantine=new(StringComparer.Ordinal);
    private readonly SortedSet<Entry> ready=new(Comparer<Entry>.Create((a,b)=>{var compare=a.InUse.CompareTo(b.InUse);if(compare!=0)return compare;compare=a.Order.CompareTo(b.Order);return compare!=0?compare:StringComparer.Ordinal.Compare(a.Value.Address,b.Value.Address);}));
    private TaskCompletionSource changed=Signal();private long sequence;private int expired,evicted,refills;private string state="Ready",error="";
    public int Target { get; }
    public ExpiringProxyPool(int target,int ttlSeconds,TimeProvider? timeProvider=null)
    {
        if(target is <1 or >8192||ttlSeconds is <1 or >3600)throw new ArgumentOutOfRangeException();Target=target;clock=timeProvider??TimeProvider.System;
        ttl=checked((long)(ttlSeconds*(double)clock.TimestampFrequency));lead=checked((long)(Math.Min(10,ttlSeconds/6d)*clock.TimestampFrequency));retryDelay=checked((long)(Math.Min(3,Math.Max(1,ttlSeconds/10d))*clock.TimestampFrequency));
    }
    private static TaskCompletionSource Signal()=>new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void Pulse(){var previous=changed;changed=Signal();previous.TrySetResult();}
    private void Trim(long now)
    {
        foreach(var node in entries.Values.Where(e=>e.Expires<=now).ToArray()){ready.Remove(node);entries.Remove(node.Value.Address);expired++;}
        var restored=false;foreach(var node in entries.Values.Where(e=>e.RetryAfter>0&&e.RetryAfter<=now).ToArray()){node.RetryAfter=0;ready.Add(node);restored=true;}
        if(restored&&ready.Count>0){state="Ready";error="";}
        foreach(var key in quarantine.Where(p=>p.Value<=now).Select(p=>p.Key).ToArray())quarantine.Remove(key);
    }
    public long Timestamp=>clock.GetTimestamp();
    public bool NeedsRefill { get {lock(sync){var now=Timestamp;Trim(now);return entries.Values.Count(e=>e.Expires>now+lead)<Target;}} }
    public void BeginRefill(){lock(sync){state="Extracting";error="";}}
    public void RefillFailed(string message){lock(sync){state="WaitingRefill";error=message;Pulse();}}
    public void Merge(IReadOnlyList<LiveProxyEntry> batch,long requestedAt)
    {
        lock(sync)
        {
            var now=Timestamp;Trim(now);var expires=requestedAt+ttl;
            if(expires<=now){state="WaitingRefill";error="提取耗时超过IP有效期，未使用该批。";Pulse();return;}
            foreach(var item in batch.DistinctBy(e=>e.Address))
            {
                if(quarantine.ContainsKey(item.Address))continue;
                if(entries.TryGetValue(item.Address,out var existing)){existing.Expires=expires;continue;}
                if(entries.Count>=Target)
                {
                    var retiring=entries.Values.Where(e=>e.Expires<=now+lead).MinBy(e=>e.Expires);
                    if(retiring is null)continue;ready.Remove(retiring);entries.Remove(retiring.Value.Address);
                }
                var node=new Entry{Value=item,Expires=expires,Order=++sequence};entries.Add(item.Address,node);ready.Add(node);
            }
            refills++;state=entries.Count>0?"Ready":"WaitingRefill";error=entries.Count>0?"":"新批次没有可用入口（重复、隔离或已过期）。";Pulse();
        }
    }
    public async ValueTask<Lease> AcquireAsync(CancellationToken token=default,bool waitForRefill=true)
    {
        while(true)
        {
            Task wait;var retryMilliseconds=0;lock(sync)
            {
                var now=Timestamp;Trim(now);if(ready.Min is { } node){ready.Remove(node);node.InUse++;node.Order=++sequence;ready.Add(node);return new Lease(this,node);}
                var next=entries.Values.Where(e=>e.RetryAfter>now).MinBy(e=>e.RetryAfter);
                if(next is not null){state="Cooling";error="入口质量重试冷却中；保留IP，稍后重新使用。";retryMilliseconds=(int)Math.Clamp((next.RetryAfter-now)*1000d/clock.TimestampFrequency,1,250);}
                else{state="WaitingRefill";if(!waitForRefill)throw new IOException("没有有效入口，且未配置补池器。");}
                wait=changed.Task;
            }
            if(retryMilliseconds>0)await Task.WhenAny(wait,Task.Delay(retryMilliseconds,token)).ConfigureAwait(false);
            else await wait.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
    }
    /// <summary>Temporarily stop assigning one low-quality entry without deleting it.
    /// Existing in-flight leases remain valid; new workers select another entry and this
    /// address automatically returns after a short retry delay if its TTL is still valid.</summary>
    public void Defer(Lease lease)
    {
        lock(sync)
        {
            var now=Timestamp;if(!entries.TryGetValue(lease.Value.Address,out var node)||!ReferenceEquals(node,lease.Node)||node.Expires<=now)return;
            ready.Remove(node);node.RetryAfter=Math.Min(node.Expires,Math.Max(node.RetryAfter,now+retryDelay));state=ready.Count>0?"Ready":"Cooling";error=ready.Count>0?"":"入口质量重试冷却中；保留IP，稍后重新使用。";Pulse();
        }
    }
    public void Evict(Lease lease)
    {
        lock(sync)
        {
            var address=lease.Value.Address;quarantine[address]=Timestamp+ttl;
            lease.Node.Failed=true;if(entries.Remove(address,out var node)){node.Failed=true;ready.Remove(node);evicted++;}Pulse();
        }
    }
    public LiveProxyPoolView Snapshot(){lock(sync){var now=Timestamp;Trim(now);return new(Target,entries.Count,entries.Values.Count(e=>e.RetryAfter>now),expired,evicted,refills,state,error);}}
    public sealed class Lease:IDisposable
    {
        private ExpiringProxyPool? owner;private readonly Entry node;
        internal Entry Node=>node;
        internal Lease(ExpiringProxyPool owner,Entry node){this.owner=owner;this.node=node;}
        public LiveProxyEntry Value=>node.Value;
        public bool Valid { get {var pool=owner;if(pool is null)return false;lock(pool.sync)return node.Expires>pool.Timestamp&&!node.Failed;} }
        public void Dispose(){var pool=Interlocked.Exchange(ref owner,null);if(pool is null)return;lock(pool.sync){var active=pool.entries.TryGetValue(Value.Address,out var current)&&ReferenceEquals(node,current);if(active)pool.ready.Remove(node);node.InUse--;if(active&&node.RetryAfter<=pool.Timestamp)pool.ready.Add(node);pool.Pulse();}}
    }
}
