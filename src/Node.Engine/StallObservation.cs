using System.Diagnostics;
using Node.Contracts;
namespace Node.Engine;

// Passive observation only. Monitor acquisition, reentrancy and release semantics
// match lock(gate). Never calls I/O, user code or another monitor while recording.
internal sealed class WorkspaceLockObservation
{
    private string current="",last="",maxWaitSite="",maxHoldSite="";private long since,acquisitions,lastWaitTicks,lastHoldTicks,maxWaitTicks,maxHoldTicks;private int waiting;
    private static bool Max(ref long target,long value){long old;do{old=Volatile.Read(ref target);if(old>=value)return false;}while(Interlocked.CompareExchange(ref target,value,old)!=old);return true;}
    internal Scope Observe(object gate,string site)
    {
        var start=Stopwatch.GetTimestamp();Interlocked.Increment(ref waiting);
        try{Monitor.Enter(gate);}finally{Interlocked.Decrement(ref waiting);}
        return ObserveAcquired(gate,site,start);
    }
    // Takes responsibility for exactly the monitor level already acquired by
    // Monitor.TryEnter. No additional Enter and no extra Exit are introduced.
    internal Scope ObserveAcquired(object gate,string site,long? waitStarted=null)
    {
        var entered=Stopwatch.GetTimestamp();var wait=waitStarted is { } start?entered-start:0;Interlocked.Exchange(ref lastWaitTicks,wait);if(Max(ref maxWaitTicks,wait))Volatile.Write(ref maxWaitSite,site);Interlocked.Increment(ref acquisitions);
        var scope=new Scope(this,gate,site,entered,current,Volatile.Read(ref since));Volatile.Write(ref since,entered);Volatile.Write(ref current,site);return scope;
    }
    internal WorkspaceLockSample Capture()
    {
        var site=Volatile.Read(ref current);var start=Volatile.Read(ref since);
        return new(){Coverage="selected workspace sites; uninstrumented holders remain possible",CurrentSite=site,CurrentHoldMs=site.Length==0||start==0?0:Stopwatch.GetElapsedTime(start).TotalMilliseconds,Waiting=Volatile.Read(ref waiting),Acquisitions=Interlocked.Read(ref acquisitions),LastSite=Volatile.Read(ref last),MaxHoldSite=Volatile.Read(ref maxHoldSite),MaxWaitSite=Volatile.Read(ref maxWaitSite),LastWaitMs=Ms(Interlocked.Read(ref lastWaitTicks)),LastHoldMs=Ms(Interlocked.Read(ref lastHoldTicks)),MaxWaitMs=Ms(Interlocked.Read(ref maxWaitTicks)),MaxHoldMs=Ms(Interlocked.Read(ref maxHoldTicks))};
    }
    private static double Ms(long ticks)=>ticks*1000d/Stopwatch.Frequency;
    internal readonly struct Scope(WorkspaceLockObservation owner,object gate,string site,long entered,string previous,long previousSince):IDisposable
    {
        public void Dispose()
        {
            var held=Stopwatch.GetTimestamp()-entered;Interlocked.Exchange(ref owner.lastHoldTicks,held);if(Max(ref owner.maxHoldTicks,held))Volatile.Write(ref owner.maxHoldSite,site);Volatile.Write(ref owner.last,site);Volatile.Write(ref owner.current,previous);Volatile.Write(ref owner.since,previousSince);Monitor.Exit(gate);
        }
    }
}

// Only the ordered consumer writes these counters. Readers get approximate,
// lock-free aggregates; no rows, credentials, endpoints or response text leave it.
internal sealed class OrderedCommitObservation
{
    private static readonly string[] Names=["Idle","ConsumeResult","DrainOrdered","WriteOrderedRow","SqlAppend","EvidenceAppend","Commit","FlushResults","ProcessMetrics","CheckpointSave","FlushDiagnosticFiles","SqliteCommit","SqliteBeginTransaction","FlushEvidence","FlushDeviceIndex","FlushDurationIndex","FlushSrpIndex","FlushRows","FlushCategories"];
    private readonly long[] counts=new long[Names.Length],lastTicks=new long[Names.Length],maxTicks=new long[Names.Length],totalTicks=new long[Names.Length];
    private int phase;private long phaseSince=Stopwatch.GetTimestamp();
    internal int Waiting,HeadReturned;internal long HeadRow,ActualRowsWritten,PublishedAt;
    internal Scope Measure(int index)
    {
        var now=Stopwatch.GetTimestamp();var scope=new Scope(this,index,now,Volatile.Read(ref phase),Volatile.Read(ref phaseSince));Volatile.Write(ref phaseSince,now);Volatile.Write(ref phase,index);return scope;
    }
    internal OrderedCommitSample Capture(long publishedRows,int deadlineSeconds,Func<long,(long ClaimedAt,long ProgressAt)?> claimedAt,CheckpointPersistenceSample? checkpoint=null)
    {
        var current=Volatile.Read(ref phase);var start=Volatile.Read(ref phaseSince);var head=Interlocked.Read(ref HeadRow);var claimed=claimedAt(head);var published=Interlocked.Read(ref PublishedAt);
        // Aggregate phase can describe the background checkpoint while the
        // consumer is idle. Always expose the owner and raw consumer phase so a
        // slow history save is never misreported as a blocked result consumer.
        var checkpointActive=current==0&&checkpoint is {Phase:not "Idle"};
        return new(){CheckpointPersistence=checkpoint,Phase=checkpointActive?"CheckpointSave":Names[current],PhaseOwner=checkpointActive?"CheckpointWriter":"ResultConsumer",ConsumerPhase=Names[current],PhaseAgeMs=checkpointActive?checkpoint!.PhaseAgeMs:current==0?0:Stopwatch.GetElapsedTime(start).TotalMilliseconds,NextPhysicalRow=head,HeadClaimed=claimed.HasValue,HeadClaimAgeMs=claimed is { } at?Stopwatch.GetElapsedTime(at.ClaimedAt).TotalMilliseconds:0,HeadInactiveMs=claimed is { ProgressAt: >0 } active?Stopwatch.GetElapsedTime(active.ProgressAt).TotalMilliseconds:null,HeadResultQueued=claimed is { ProgressAt: <0 },RowDeadlineKind="NoProgress",HeadReturned=Volatile.Read(ref HeadReturned)!=0,WaitingResults=Volatile.Read(ref Waiting),ActualRowsWritten=Interlocked.Read(ref ActualRowsWritten),PublishedRowsCommitted=publishedRows,PublishedAgeMs=published==0?null:Stopwatch.GetElapsedTime(published).TotalMilliseconds,RowDeadlineSeconds=deadlineSeconds,Timings=Enumerable.Range(1,Names.Length-1).Select(i=>new StallPhaseSample(Names[i],Interlocked.Read(ref counts[i]),Ms(Interlocked.Read(ref lastTicks[i])),Ms(Interlocked.Read(ref maxTicks[i]))){TotalMs=Ms(Interlocked.Read(ref totalTicks[i]))}).ToList()};
    }
    private static double Ms(long ticks)=>ticks*1000d/Stopwatch.Frequency;
    internal readonly struct Scope(OrderedCommitObservation owner,int index,long started,int previous,long previousSince):IDisposable
    {
        public void Dispose()
        {
            var ticks=Stopwatch.GetTimestamp()-started;Interlocked.Increment(ref owner.counts[index]);Interlocked.Add(ref owner.totalTicks[index],ticks);Interlocked.Exchange(ref owner.lastTicks[index],ticks);long old;do{old=Volatile.Read(ref owner.maxTicks[index]);if(old>=ticks)break;}while(Interlocked.CompareExchange(ref owner.maxTicks[index],ticks,old)!=old);
            Volatile.Write(ref owner.phase,previous);Volatile.Write(ref owner.phaseSince,previousSince);
        }
    }
}

// Each persistence destination has one ordered consumer. This observer never waits
// on the writer, SQLite, workspace monitor or filesystem.
internal sealed class CheckpointPersistenceObservation
{
    private readonly long[] counts=new long[3],last=new long[3],maximum=new long[3];
    private readonly int[] active=new int[3];private readonly long[] since=new long[3];
    internal Scope Measure(int stage){var at=Stopwatch.GetTimestamp();Volatile.Write(ref since[stage],at);Volatile.Write(ref active[stage],1);return new(this,stage,at);}
    internal CheckpointPersistenceSample Capture()
    {
        var metadata=Volatile.Read(ref active[1])!=0;var history=Volatile.Read(ref active[2])!=0;
        var stage=history?2:metadata?1:0;var at=Volatile.Read(ref since[stage]);
        return new(){MetadataActive=metadata,HistoryActive=history,Phase=stage==1?"MetadataFile":stage==2?"HistorySqlite":"Idle",PhaseAgeMs=stage==0?0:Stopwatch.GetElapsedTime(at).TotalMilliseconds,
            MetadataWrites=Interlocked.Read(ref counts[1]),LastMetadataMs=Ms(Interlocked.Read(ref last[1])),MaxMetadataMs=Ms(Interlocked.Read(ref maximum[1])),
            HistoryWrites=Interlocked.Read(ref counts[2]),LastHistoryMs=Ms(Interlocked.Read(ref last[2])),MaxHistoryMs=Ms(Interlocked.Read(ref maximum[2]))};
    }
    private static double Ms(long ticks)=>ticks*1000d/Stopwatch.Frequency;
    internal readonly struct Scope(CheckpointPersistenceObservation owner,int stage,long at):IDisposable
    {
        public void Dispose(){var ticks=Stopwatch.GetTimestamp()-at;Interlocked.Increment(ref owner.counts[stage]);Interlocked.Exchange(ref owner.last[stage],ticks);long old;do{old=Volatile.Read(ref owner.maximum[stage]);if(old>=ticks)break;}while(Interlocked.CompareExchange(ref owner.maximum[stage],ticks,old)!=old);Volatile.Write(ref owner.active[stage],0);}
    }
}
