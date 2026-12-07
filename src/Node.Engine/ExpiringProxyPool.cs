namespace Node.Engine;

public sealed record LiveProxyEntry(string Address,int CatalogId);
public sealed record LiveProxyPoolView(int Target,int RefillFloor,int Available,int Usable,int Cooling,int Expired,int Evicted,int Refills,string State,string Error);

/// <summary>Bounded least-used shared leases. No exclusive-IP cap on async concurrency.</summary>
public sealed class ExpiringProxyPool
{
    public const int PreparationFailureThreshold=3;
    public const int QualityFailureThreshold=3;
    internal sealed class Entry
    {
        public required LiveProxyEntry Value;public long Expires,Order,RetryAfter;public int InUse,PreparationFailures,QualityScore;public bool Retiring;
    }
    private readonly object sync=new();private readonly TimeProvider clock;private readonly long ttl,lead,retryDelay;private readonly int refillFloor;
    private readonly Dictionary<string,Entry> entries=new(StringComparer.Ordinal);
    private readonly Dictionary<string,long> quarantine=new(StringComparer.Ordinal);
    private readonly SortedSet<Entry> ready=new(Comparer<Entry>.Create((a,b)=>{var compare=a.InUse.CompareTo(b.InUse);if(compare!=0)return compare;compare=a.Order.CompareTo(b.Order);return compare!=0?compare:StringComparer.Ordinal.Compare(a.Value.Address,b.Value.Address);}));
    private TaskCompletionSource changed=Signal();private long sequence;private int expired,evicted,refills;private bool filledTarget;private string state="Ready",error="";
    public int Target { get; }
    public ExpiringProxyPool(int target,int ttlSeconds,TimeProvider? timeProvider=null,int? refillFloor=null)
    {
        if(target is <1 or >8192||ttlSeconds is <1 or >3600)throw new ArgumentOutOfRangeException();Target=target;clock=timeProvider??TimeProvider.System;
        this.refillFloor=Math.Clamp(refillFloor??Math.Min(100,Math.Max(1,(target+1)/2)),1,target);
        ttl=checked((long)(ttlSeconds*(double)clock.TimestampFrequency));lead=checked((long)(Math.Min(10,ttlSeconds/6d)*clock.TimestampFrequency));retryDelay=checked((long)(Math.Min(3,Math.Max(1,ttlSeconds/10d))*clock.TimestampFrequency));
    }
    private static TaskCompletionSource Signal()=>new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void Pulse(){var previous=changed;changed=Signal();previous.TrySetResult();}
    private void Trim(long now)
    {
        foreach(var node in entries.Values.Where(e=>e.Expires<=now).ToArray()){ready.Remove(node);entries.Remove(node.Value.Address);expired++;}
        foreach(var node in entries.Values.Where(e=>!e.Retiring&&e.RetryAfter>0&&e.RetryAfter<=now).ToArray()){node.RetryAfter=0;ready.Add(node);}
        if(state!="Extracting")UpdateAvailability(now);
        foreach(var key in quarantine.Where(p=>p.Value<=now).Select(p=>p.Key).ToArray())quarantine.Remove(key);
    }
    private void UpdateAvailability(long now)
    {
        if(UsableCount(now)>0){state="Ready";error="";return;}
        state=entries.Values.Any(e=>!e.Retiring&&e.RetryAfter>now&&e.Expires>now+lead)?"Cooling":"WaitingRefill";
        error=state=="Cooling"?"入口质量冷却中；等待可分配入口。":"没有新鲜可分配入口，等待补池。";
    }
    public long Timestamp=>clock.GetTimestamp();
    public int RefillFloor=>refillFloor;
    private int UsableCount(long now)=>entries.Values.Count(e=>!e.Retiring&&e.RetryAfter<=now&&e.Expires>now+lead);
    public int RefillDemand { get {lock(sync){var now=Timestamp;Trim(now);var fresh=entries.Values.Count(e=>!e.Retiring&&e.Expires>now+lead);var usable=UsableCount(now);return filledTarget?(usable<RefillFloor?Target-usable:0):Math.Max(0,Target-fresh);}} }
    public bool NeedsRefill=>RefillDemand>0;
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
                if(entries.TryGetValue(item.Address,out var existing)){if(!existing.Retiring)existing.Expires=expires;continue;}
                if(entries.Values.Count(e=>!e.Retiring)>=Target)
                {
                    var retiring=entries.Values.Where(e=>!e.Retiring&&(e.QualityScore<0||e.RetryAfter>now||e.Expires<=now+lead)).OrderBy(e=>e.QualityScore).ThenByDescending(e=>e.RetryAfter>now).ThenBy(e=>e.Expires).FirstOrDefault();
                    if(retiring is null)continue;BeginRetire(retiring,now,"新入口替换低分或临期入口；在途请求继续完成。");
                }
                var node=new Entry{Value=item,Expires=expires,Order=++sequence};entries.Add(item.Address,node);ready.Add(node);
            }
            filledTarget|=entries.Values.Count(e=>!e.Retiring)>=Target;refills++;state=ready.Count>0?"Ready":"WaitingRefill";error=ready.Count>0?"":"新批次没有可用入口（重复、隔离或已过期）。";Pulse();
        }
    }
    public async ValueTask<Lease> AcquireAsync(CancellationToken token=default,bool waitForRefill=true,string? excludeAddress=null,IReadOnlySet<string>? excludeAddresses=null)
    {
        while(true)
        {
            Task wait;var retryMilliseconds=0;lock(sync)
            {
                var now=Timestamp;Trim(now);var node=ready.FirstOrDefault(e=>!e.Retiring&&e.RetryAfter<=now&&e.Expires>now+lead&&(string.IsNullOrEmpty(excludeAddress)||!StringComparer.OrdinalIgnoreCase.Equals(e.Value.Address,excludeAddress))&&(excludeAddresses is null||!excludeAddresses.Contains(e.Value.Address)));if(node is not null){ready.Remove(node);node.InUse++;node.Order=++sequence;ready.Add(node);return new Lease(this,node);}
                var next=entries.Values.Where(e=>!e.Retiring&&e.RetryAfter>now&&e.Expires>now+lead).MinBy(e=>e.RetryAfter);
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
            var now=Timestamp;if(!entries.TryGetValue(lease.Value.Address,out var node)||!ReferenceEquals(node,lease.Node)||node.Expires<=now||node.Retiring)return;
            ready.Remove(node);node.RetryAfter=Math.Min(node.Expires,Math.Max(node.RetryAfter,now+retryDelay));state=ready.Count>0?"Ready":"Cooling";error=ready.Count>0?"":"入口质量重试冷却中；保留IP，稍后重新使用。";Pulse();
        }
    }
    /// <summary>Uncertain business/transport quality signal, NOT proof of a broken tunnel.
    /// Scores start at0; failures subtract1 and definitive responses recover1 (at most0).
    /// Maintenance, not the Worker, chooses the worst score at/below-3 for retirement.</summary>
    public void ReportQualityFailure(Lease lease)
    {
        lock(sync)
        {
            if(entries.TryGetValue(lease.Value.Address,out var node)&&ReferenceEquals(node,lease.Node)&&!node.Retiring&&node.Expires>Timestamp)
                node.QualityScore=Math.Max(-100,node.QualityScore-1);
        }
        Defer(lease);
    }
    public void ReportBusinessSuccess(Lease lease)
    {
        lock(sync)
            if(entries.TryGetValue(lease.Value.Address,out var node)&&ReferenceEquals(node,lease.Node)&&!node.Retiring&&node.Expires>Timestamp)
                node.QualityScore=Math.Min(0,node.QualityScore+1);
    }
    /// <summary>One bounded maintenance action; retire only the worst eligible entry.
    /// Existing leases stay valid until TTL, but may not start another account.</summary>
    public int RetireLowestQuality()
    {
        lock(sync)
        {
            var now=Timestamp;Trim(now);
            var worst=entries.Values.Where(e=>!e.Retiring&&e.QualityScore<=-QualityFailureThreshold).OrderBy(e=>e.QualityScore).ThenBy(e=>e.Order).FirstOrDefault();
            if(worst is null)return 0;
            BeginRetire(worst,now,"低分入口已停止分配；在途请求完成后清理并补池。");return 1;
        }
    }
    /// <summary>Preparation health callback. Success from any worker clears the shared
    /// consecutive-failure score, so one unlucky worker cannot delete an IP that other
    /// workers are using successfully.</summary>
    public void ReportPreparationSuccess(Lease lease)
    {
        lock(sync)
        {
            if(entries.TryGetValue(lease.Value.Address,out var node)&&ReferenceEquals(node,lease.Node)&&!node.Retiring)
            {
                node.PreparationFailures=0;
                if(node.RetryAfter>0){ready.Remove(node);node.RetryAfter=0;ready.Add(node);Pulse();}
            }
        }
    }
    /// <summary>Records one failed device-registration/public-header attempt. At three
    /// consecutive failures the entry stops accepting new leases. Existing leases stay
    /// valid and the entry is removed only after their final Dispose.</summary>
    public bool ReportPreparationFailure(Lease lease)
    {
        lock(sync)
        {
            var now=Timestamp;
            if(!entries.TryGetValue(lease.Value.Address,out var node)||!ReferenceEquals(node,lease.Node)||node.Expires<=now)return true;
            if(node.Retiring)return true;
            if(++node.PreparationFailures<PreparationFailureThreshold)return false;
            BeginRetire(node,now,"设备注册/公共头连续失败，入口停止分配；现有线程完成后删除。");return true;
        }
    }
    private void BeginRetire(Entry node,long now,string message)
    {
        if(node.Retiring)return;
        node.Retiring=true;ready.Remove(node);quarantine[node.Value.Address]=now+ttl;evicted++;
        if(node.InUse==0)entries.Remove(node.Value.Address);
        state=ready.Count>0?"Ready":"WaitingRefill";error=ready.Count>0?"":message;Pulse();
    }
    public void Evict(Lease lease)
    {
        lock(sync)
        {
            if(entries.TryGetValue(lease.Value.Address,out var node)&&ReferenceEquals(node,lease.Node))
                BeginRetire(node,Timestamp,"坏入口已停止分配；现有线程完成后删除并补池。");
        }
    }
    /// <summary>Starts a clean final-retry generation without counting the intentional
    /// rotation as a quality eviction. Call only after ordinary workers released leases.</summary>
    public int ResetForFreshBatch()
    {
        lock(sync)
        {
            var now=Timestamp;Trim(now);var removed=entries.Count;
            foreach(var node in entries.Values)quarantine[node.Value.Address]=now+ttl;
            entries.Clear();ready.Clear();filledTarget=false;state="WaitingRefill";
            error="普通队列完成，正在提取末尾重试专用的新入口。";Pulse();return removed;
        }
    }
    public LiveProxyPoolView Snapshot(){lock(sync){var now=Timestamp;Trim(now);return new(Target,RefillFloor,entries.Values.Count(e=>!e.Retiring),UsableCount(now),entries.Values.Count(e=>!e.Retiring&&e.RetryAfter>now),expired,evicted,refills,state,error);}}
    public sealed class Lease:IDisposable
    {
        private ExpiringProxyPool? owner;private readonly Entry node;
        internal Entry Node=>node;
        internal Lease(ExpiringProxyPool owner,Entry node){this.owner=owner;this.node=node;}
        public LiveProxyEntry Value=>node.Value;
        public int QualityScore{get{var pool=owner;if(pool is null)return node.QualityScore;lock(pool.sync)return node.QualityScore;}}
        // Valid is for an already-claimed account: retirement does not interrupt it.
        public bool Valid { get {var pool=owner;if(pool is null)return false;lock(pool.sync)return node.Expires>pool.Timestamp;} }
        // Admission uses the same freshness boundary as refill/Usable (50s for TTL60).
        public bool CanStartAccount { get {var pool=owner;if(pool is null)return false;lock(pool.sync){var now=pool.Timestamp;return !node.Retiring&&node.RetryAfter<=now&&node.Expires>now+pool.lead;}} }
        public void Dispose(){var pool=Interlocked.Exchange(ref owner,null);if(pool is null)return;lock(pool.sync){var active=pool.entries.TryGetValue(Value.Address,out var current)&&ReferenceEquals(node,current);if(active)pool.ready.Remove(node);node.InUse--;if(active&&node.Retiring&&node.InUse==0)pool.entries.Remove(Value.Address);else if(active&&!node.Retiring&&node.RetryAfter<=pool.Timestamp)pool.ready.Add(node);pool.Pulse();}}
    }
}
