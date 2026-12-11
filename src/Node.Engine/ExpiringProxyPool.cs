namespace Node.Engine;

public sealed record LiveProxyEntry(string Address,int CatalogId);
public sealed record LiveProxyPoolView(int Target,int RefillFloor,int Available,int Usable,int Cooling,int Expired,int Evicted,int Refills,string State,string Error)
{
    public int Draining {get;init;}
    public int Retained {get;init;}
    public int Rotations {get;init;}
}

/// <summary>One local pool lock. No I/O under it. Indexed deadlines and bounded64-entry work slices.</summary>
public sealed class ExpiringProxyPool
{
    public const int PreparationFailureThreshold=3,QualityFailureThreshold=3;
    private const int Slice=64;
    internal sealed class Entry
    {
        public required LiveProxyEntry Value;public long Id,Expires,Order,RetryAfter;public int InUse,PreparationFailures,QualityScore;
        public bool Fresh,Cooling,NormalDraining;public LinkedListNode<Entry>? CoolLink;
    }
    // Pool-only links: an old healthy Lease must not retain all subsequently inserted entries.
    private sealed class Link(Entry node){public readonly Entry Node=node;public Link? Next;}
    private readonly object sync=new();private readonly TimeProvider clock;private readonly long ttl,lead,retryDelay,refreshDelay;private readonly int refillFloor;private readonly bool rotateBatches;
    private readonly Dictionary<string,Entry> entries=new(StringComparer.Ordinal);
    // Only the existing final-recheck fresh-IP requirement uses exclusions. Fault deletion adds NONE.
    private readonly Dictionary<string,long> deferredExcludedUntil=new(StringComparer.Ordinal);
    private readonly PriorityQueue<(Entry? Node,string? Address,int Kind),long> deadlines=new();
    private static readonly IComparer<Entry> ReadyOrder=Comparer<Entry>.Create((a,b)=>{var c=a.InUse.CompareTo(b.InUse);if(c!=0)return c;c=a.Order.CompareTo(b.Order);return c!=0?c:StringComparer.Ordinal.Compare(a.Value.Address,b.Value.Address);});
    private static readonly IComparer<Entry> ScoreOrder=Comparer<Entry>.Create((a,b)=>{var c=a.QualityScore.CompareTo(b.QualityScore);return c!=0?c:a.Id.CompareTo(b.Id);});
    private readonly SortedSet<Entry> scored=new(ScoreOrder),stale=new(Comparer<Entry>.Create((a,b)=>a.Id.CompareTo(b.Id)));
    private SortedSet<Entry> ready=new(ReadyOrder);private SortedSet<Entry>? incomingReady;private HashSet<Entry>? incoming;
    private readonly LinkedList<Entry> cooling=new();private Link? head,tail,retireCursor;
    private long readyVersion,sequence,retiredThrough,rotationBoundary,nextRefresh=long.MaxValue,incomingOrigin=long.MaxValue;
    private int activeCount,coolingCount,incomingCooling,expired,evicted,refills,rotations,maxEventChunk,maxMergeChunk,maxAcquireChunk;private long eventSteps;
    private bool filledTarget,extracting;private string state="Ready",error="";private TaskCompletionSource changed=Signal();
    public int Target{get;}
    /// <summary>网关模式：只有一条入口时，任何"淘汰/退役"都不得真的把它摘掉。</summary>
    private readonly bool keepSoleEntry;
    public ExpiringProxyPool(int target,int ttlSeconds,TimeProvider? timeProvider=null,int? refillFloor=null,bool rotateBatches=false,bool keepSoleEntry=false)
    {
        this.keepSoleEntry=keepSoleEntry;
        if(target is <1 or >8192||ttlSeconds is <1 or >3600)throw new ArgumentOutOfRangeException();Target=target;clock=timeProvider??TimeProvider.System;this.rotateBatches=rotateBatches;
        this.refillFloor=Math.Clamp(refillFloor??Math.Min(100,Math.Max(1,(target+1)/2)),1,target);
        ttl=checked((long)(ttlSeconds*(double)clock.TimestampFrequency));lead=checked((long)(Math.Min(10,ttlSeconds/6d)*clock.TimestampFrequency));retryDelay=checked((long)(Math.Min(3,Math.Max(1,ttlSeconds/10d))*clock.TimestampFrequency));refreshDelay=Math.Max(1,Math.Min(30*clock.TimestampFrequency,(ttl-lead)*3/4));
    }
    private static TaskCompletionSource Signal()=>new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void Pulse(){var old=changed;changed=Signal();old.TrySetResult();}
    public long Timestamp=>clock.GetTimestamp();public int RefillFloor=>refillFloor;
    private bool Mapped(Entry n)=>entries.TryGetValue(n.Value.Address,out var current)&&ReferenceEquals(n,current);
    private bool Draining(Entry n)=>n.NormalDraining||n.Id<=retiredThrough&&Mapped(n);
    private bool Admissible(Entry n,long now)=>!Draining(n)&&n.RetryAfter<=now&&n.Expires>now+lead;
    private void RemoveReady(Entry n){if(ready.Remove(n))readyVersion++;if(incoming?.Contains(n)==true)incomingReady!.Remove(n);}
    private void AddReady(Entry n,long now){if(!Mapped(n)||!Admissible(n,now))return;if(ready.Add(n))readyVersion++;if(incoming?.Contains(n)==true)incomingReady!.Add(n);}
    private void EndCooling(Entry n)
    {
        if(!n.Cooling)return;n.Cooling=false;if(!Draining(n))coolingCount--;if(incoming?.Contains(n)==true)incomingCooling--;
        if(n.CoolLink is {} link)cooling.Remove(link);n.CoolLink=null;
    }
    // Physical local removal. A fault does NOT mark other holders' references as retiring.
    private void RemoveEntry(Entry n)
    {
        if(!Mapped(n))return;RemoveReady(n);scored.Remove(n);stale.Remove(n);EndCooling(n);if(!Draining(n))activeCount--;
        incoming?.Remove(n);n.NormalDraining=Draining(n);entries.Remove(n.Value.Address);
    }
    private void ExcludeForFinalRecheck(string address,long until)
    {
        if(deferredExcludedUntil.TryGetValue(address,out var previous)){if(until>previous)deferredExcludedUntil[address]=until;return;}
        deferredExcludedUntil[address]=until;deadlines.Enqueue((null,address,4),until);
    }
    private bool Due(long now)=>retireCursor is not null||head is not null&&!Mapped(head.Node)||deadlines.TryPeek(out _,out var at)&&at<=now;
    private bool Step(long now)
    {
        var count=0;
        while(count<Slice)
        {
            if(head is not null&&!Mapped(head.Node)){head=head.Next;if(head is null)tail=null;count++;continue;}
            if(retireCursor is {} link)
            {
                var old=link.Node;
                if(old.Id>retiredThrough){retireCursor=null;continue;}
                retireCursor=link.Next;scored.Remove(old);stale.Remove(old);
                if(Mapped(old)){EndCooling(old);if(old.InUse==0)RemoveEntry(old);}count++;continue;
            }
            if(!deadlines.TryPeek(out _,out var at)||at>now)break;
            var ev=deadlines.Dequeue();count++;
            if(ev.Kind==4){if(ev.Address is {} key&&deferredExcludedUntil.TryGetValue(key,out var until)){if(until<=now)deferredExcludedUntil.Remove(key);else deadlines.Enqueue(ev,until);}continue;}
            var n=ev.Node!;if(!Mapped(n))continue;
            if(ev.Kind==1){if(n.Expires>now){deadlines.Enqueue(ev,n.Expires);continue;}RemoveEntry(n);expired++;}
            else if(ev.Kind==2)
            {
                if(n.Expires>now+lead){deadlines.Enqueue(ev,n.Expires-lead);continue;}
                if(n.Fresh){n.Fresh=false;RemoveReady(n);if(!Draining(n))stale.Add(n);}
                // A partial replacement that already aged out cannot count as a fresh replacement.
                if(incoming?.Contains(n)==true)RemoveEntry(n);
            }
            else if(ev.Kind==3){if(n.RetryAfter>now){deadlines.Enqueue(ev,n.RetryAfter);continue;}EndCooling(n);AddReady(n,now);}
        }
        maxEventChunk=Math.Max(maxEventChunk,count);eventSteps+=count;if(count>0)Pulse();if(!extracting)Availability(now);return Due(now);
    }
    private void Maintain(){while(true){bool more;lock(sync)more=Step(Timestamp);if(!more)return;Thread.Yield();}}
    private async ValueTask MaintainAsync(CancellationToken token){while(true){token.ThrowIfCancellationRequested();bool more;lock(sync)more=Step(Timestamp);if(!more)return;await Task.Yield();}}
    private void Availability(long now)
    {
        if(ready.Count>0){state="Ready";error="";}else{state=coolingCount>0?"Cooling":"WaitingRefill";error=state=="Cooling"?"入口质量冷却中；等待可分配入口。":"没有新鲜可分配入口，等待补池。";}
    }
    private int Demand(long now)
    {
        if(extracting)return 0;
        if(incoming is not null)return Math.Max(0,Target-incoming.Count);
        if(rotateBatches&&now>=nextRefresh)return Target;
        return filledTarget?(ready.Count<RefillFloor?Math.Max(0,Target-ready.Count):0):Math.Max(0,Target-activeCount+stale.Count);
    }
    public int RefillDemand{get{Maintain();lock(sync)return Demand(Timestamp);}}
    public bool NeedsRefill=>RefillDemand>0;
    public bool TryBeginRefill(out int requested)
    {
        Maintain();lock(sync){var now=Timestamp;requested=Demand(now);if(requested<=0)return false;
            if(rotateBatches&&now>=nextRefresh&&incoming is null){incoming=[];incomingReady=new(ReadyOrder);incomingOrigin=long.MaxValue;rotationBoundary=sequence;}
            extracting=true;state="Extracting";error="";return true;}
    }
    public void BeginRefill(){lock(sync){extracting=true;state="Extracting";error="";}}
    public void RefillFailed(string message){lock(sync){extracting=false;state="WaitingRefill";error=message;Pulse();}}
    private Entry? Replacement()
    {
        var bad=scored.Min;if(bad is not null&&!Draining(bad))return bad;
        var cool=cooling.First?.Value;if(cool is not null&&!Draining(cool))return cool;
        var near=stale.Min;return near is not null&&!Draining(near)?near:null;
    }
    private bool AddChunk(LiveProxyEntry[] batch,int start,long requestedAt)
    {
        lock(sync)
        {
            var now=Timestamp;var expires=requestedAt+ttl;if(expires<=now+(rotateBatches?lead:0))return false;
            var end=Math.Min(start+Slice,batch.Length);maxMergeChunk=Math.Max(maxMergeChunk,end-start);
            for(var i=start;i<end;i++)
            {
                var item=batch[i];if(deferredExcludedUntil.TryGetValue(item.Address,out var until)&&until>now)continue;
                if(entries.TryGetValue(item.Address,out var existing))
                {
                    // Rotation never renews old holders or pretends a duplicate address is new blood.
                    if(!rotateBatches&&!Draining(existing)){existing.Expires=expires;if(!existing.Fresh&&expires>now+lead){existing.Fresh=true;stale.Remove(existing);deadlines.Enqueue((existing,null,2),expires-lead);AddReady(existing,now);}}
                    continue;
                }
                if(incoming is not null){if(incoming.Count>=Target)continue;}
                else if(activeCount>=Target){var victim=Replacement();if(victim is null)continue;RemoveEntry(victim);evicted++;}
                var n=new Entry{Value=item,Id=++sequence,Order=sequence,Expires=expires,Fresh=expires>now+lead};entries.Add(item.Address,n);activeCount++;
                var link=new Link(n);if(tail is null)head=link;else tail.Next=link;tail=link;
                if(incoming is not null){incoming.Add(n);incomingOrigin=Math.Min(incomingOrigin,requestedAt);}else if(rotateBatches&&nextRefresh==long.MaxValue)nextRefresh=requestedAt+refreshDelay;
                deadlines.Enqueue((n,null,1),expires);deadlines.Enqueue((n,null,2),expires-lead);AddReady(n,now);
            }
            return true;
        }
    }
    private void FinishMerge(bool valid)
    {
        lock(sync)
        {
            var now=Timestamp;
            if(incoming is not null&&incoming.Count>=Target&&incomingReady!.Count>0)
            {
                // O(1) admission cutover. Old entries are cleaned in64-entry slices outside this lock.
                retiredThrough=rotationBoundary;retireCursor??=head;activeCount=incoming.Count;coolingCount=incomingCooling;
                ready=incomingReady;readyVersion++;incoming=null;incomingReady=null;incomingCooling=0;nextRefresh=incomingOrigin+refreshDelay;rotations++;
            }
            filledTarget|=activeCount>=Target;refills++;extracting=false;Availability(now);
            if(!valid)error="提取耗时超过入口安全有效期，未使用该批；保留旧的有效入口。";
            Pulse();
        }
    }
    public void Merge(IReadOnlyList<LiveProxyEntry> batch,long requestedAt)
    {
        Maintain();var input=batch.Take(Target).DistinctBy(e=>e.Address).ToArray();var valid=requestedAt+ttl>Timestamp+(rotateBatches?lead:0);
        for(var at=0;at<input.Length;at+=Slice){valid&=AddChunk(input,at,requestedAt);Thread.Yield();}FinishMerge(valid);Maintain();
    }
    public async ValueTask MergeAsync(IReadOnlyList<LiveProxyEntry> batch,long requestedAt,CancellationToken token=default)
    {
        await MaintainAsync(token);var input=batch.Take(Target).DistinctBy(e=>e.Address).ToArray();var valid=requestedAt+ttl>Timestamp+(rotateBatches?lead:0);
        for(var at=0;at<input.Length;at+=Slice){token.ThrowIfCancellationRequested();valid&=AddChunk(input,at,requestedAt);await Task.Yield();}FinishMerge(valid);await MaintainAsync(token);
    }
    private static Entry Key(Entry n)=>new(){Value=n.Value,InUse=n.InUse,Order=n.Order};
    private static readonly Entry MaximumKey=new(){Value=new("\uffff",0),InUse=int.MaxValue,Order=long.MaxValue};
    public async ValueTask<Lease> AcquireAsync(CancellationToken token=default,bool waitForRefill=true,string? excludeAddress=null,IReadOnlySet<string>? excludeAddresses=null)
    {
        Entry? cursor=null;SortedSet<Entry>? scanned=null;long scannedVersion=-1;
        while(true)
        {
            token.ThrowIfCancellationRequested();Task wait;bool more;int retry;
            lock(sync)
            {
                var now=Timestamp;more=Step(now);if(!ReferenceEquals(scanned,ready)){cursor=null;scanned=ready;}if(cursor is null)scannedVersion=readyVersion;
                Entry? found=null;var inspected=0;
                var range=cursor is null?ready:ready.GetViewBetween(cursor,MaximumKey);
                foreach(var n in range)
                {
                    if(cursor is not null&&ReadyOrder.Compare(n,cursor)<=0)continue;
                    cursor=Key(n);inspected++;if(Admissible(n,now)&&(string.IsNullOrEmpty(excludeAddress)||!StringComparer.OrdinalIgnoreCase.Equals(n.Value.Address,excludeAddress))&&(excludeAddresses is null||!excludeAddresses.Contains(n.Value.Address))){found=n;break;}
                    if(inspected>=Slice){more=true;break;}
                }
                maxAcquireChunk=Math.Max(maxAcquireChunk,inspected);
                if(found is not null){RemoveReady(found);found.InUse++;found.Order=++sequence;AddReady(found,now);return new Lease(this,found);}
                if(!more&&scannedVersion!=readyVersion){cursor=null;more=true;}
                retry=coolingCount>0?100:0;wait=changed.Task;
                if(!more&&retry==0&&!waitForRefill)throw new IOException("没有有效入口，且未配置补池器。");
            }
            if(more){await Task.Yield();continue;}
            if(retry>0)await Task.WhenAny(wait,Task.Delay(retry,token)).ConfigureAwait(false);else await wait.WaitAsync(token).ConfigureAwait(false);
            cursor=null;token.ThrowIfCancellationRequested();
        }
    }
    public void Defer(Lease lease)
    {
        lock(sync){lease.Failed=true;var n=lease.Node;var now=Timestamp;if(!Mapped(n)||Draining(n)||n.Expires<=now)return;RemoveReady(n);
            n.RetryAfter=Math.Min(n.Expires,Math.Max(n.RetryAfter,now+retryDelay));if(!n.Cooling){n.Cooling=true;coolingCount++;n.CoolLink=cooling.AddLast(n);if(incoming?.Contains(n)==true)incomingCooling++;deadlines.Enqueue((n,null,3),n.RetryAfter);}if(!extracting)Availability(now);Pulse();}
    }
    public void ReportQualityFailure(Lease lease)
    {
        lock(sync){var n=lease.Node;if(Mapped(n)&&!Draining(n)&&n.Expires>Timestamp){scored.Remove(n);n.QualityScore=Math.Max(-100,n.QualityScore-1);scored.Add(n);}}Defer(lease);
    }
    public void ReportBusinessSuccess(Lease lease)
    {
        lock(sync){var n=lease.Node;if(Mapped(n)&&!Draining(n)&&n.Expires>Timestamp){lease.Failed=false;scored.Remove(n);n.QualityScore=Math.Min(0,n.QualityScore+1);if(n.QualityScore<0)scored.Add(n);}}
    }
    public int RetireLowestQuality()
    {
        Maintain();lock(sync){var n=scored.Min;if(keepSoleEntry&&entries.Count<=1)return 0;if(n is null||n.QualityScore>-QualityFailureThreshold)return 0;RemoveEntry(n);evicted++;if(!extracting)Availability(Timestamp);Pulse();return 1;}
    }
    public void ReportPreparationSuccess(Lease lease)
    {
        lock(sync){var n=lease.Node;if(!Mapped(n)||Draining(n))return;lease.Failed=false;n.PreparationFailures=0;if(n.Cooling){EndCooling(n);n.RetryAfter=0;AddReady(n,Timestamp);Pulse();}}
    }
    public bool ReportPreparationFailure(Lease lease)
    {
        lock(sync){lease.Failed=true;if(keepSoleEntry&&entries.Count<=1)return true;var n=lease.Node;if(!Mapped(n)||Draining(n)||n.Expires<=Timestamp)return true;if(++n.PreparationFailures<PreparationFailureThreshold)return false;RemoveEntry(n);evicted++;if(!extracting)Availability(Timestamp);Pulse();return true;}
    }
    public void Evict(Lease lease)
    {
        lock(sync){lease.Failed=true;if(!Mapped(lease.Node))return;if(keepSoleEntry&&entries.Count<=1)return;RemoveEntry(lease.Node);evicted++;if(!extracting)Availability(Timestamp);Pulse();}
    }
    public int ResetForFreshBatch()
    {
        Maintain();int removed;Link? cursor;long boundary,until;
        lock(sync){removed=entries.Count;boundary=sequence;until=Timestamp+ttl;retiredThrough=boundary;retireCursor??=head;cursor=head;ready=new(ReadyOrder);readyVersion++;incoming=null;incomingReady=null;incomingCooling=0;activeCount=coolingCount=0;filledTarget=false;nextRefresh=long.MaxValue;extracting=false;}
        // Existing final-recheck identity rule only; not a fault blacklist.
        while(cursor is not null&&cursor.Node.Id<=boundary){lock(sync){for(var i=0;i<Slice&&cursor is not null&&cursor.Node.Id<=boundary;i++,cursor=cursor.Next)ExcludeForFinalRecheck(cursor.Node.Value.Address,until);}Thread.Yield();}
        Maintain();lock(sync){state="WaitingRefill";error="普通队列完成，正在提取末尾重试专用的新入口。";Pulse();}return removed;
    }
    public LiveProxyPoolView Snapshot()
    {
        Maintain();lock(sync)return new(Target,refillFloor,activeCount,ready.Count,coolingCount,expired,evicted,refills,state,error){Draining=entries.Count-activeCount,Retained=entries.Count,Rotations=rotations};
    }
    public sealed class Lease:IDisposable
    {
        private ExpiringProxyPool? owner;private readonly Entry node;internal Entry Node=>node;internal bool Failed;
        internal Lease(ExpiringProxyPool owner,Entry node){this.owner=owner;this.node=node;}
        public LiveProxyEntry Value=>node.Value;
        public int QualityScore{get{var p=owner;if(p is null)return node.QualityScore;lock(p.sync)return node.QualityScore;}}
        public bool Valid{get{var p=owner;if(p is null)return false;lock(p.sync)return node.Expires>p.Timestamp;}}
        // Local fault removal does not revoke a healthy peer's existing reference. Normal batch drain does.
        public bool CanStartAccount{get{var p=owner;if(p is null)return false;lock(p.sync)return !Failed&&!p.Draining(node)&&node.Expires>p.Timestamp+p.lead;}}
        public void Dispose(){var p=Interlocked.Exchange(ref owner,null);if(p is null)return;lock(p.sync){var mapped=p.Mapped(node);if(mapped)p.RemoveReady(node);node.InUse--;if(mapped&&p.Draining(node)&&node.InUse==0)p.RemoveEntry(node);else if(mapped)p.AddReady(node,p.Timestamp);p.Pulse();}}
    }
}
