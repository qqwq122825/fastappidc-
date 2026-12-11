namespace Node.Engine.Verification;

/// <summary>One stage's delta inside a sampling window (typed, so no reflection is needed).</summary>
public sealed record StageDelta(string Stage,int Count,double AverageMs,double MaxMs);

/// <summary>One exit's measured request time inside a sampling window.</summary>
public sealed record RouteSample(string Stage,string Exit,int Count,double AverageMs,double MaxMs,long Failures);

/// <summary>
/// Windowed per-exit timing. The counters hold MILLISECONDS (count, total ms, max ms, failures);
/// keeping the conversion in one place prevents the ticks/milliseconds mix-up that silently
/// produced zeroed averages.
/// </summary>
public static class RouteTiming
{
    public const int Fields=4;
    public static long[] Empty()=>new long[Fields];
    public static void Record(long[] metric,double durationMs,bool failed)
    {
        Interlocked.Increment(ref metric[0]);
        Interlocked.Add(ref metric[1],(long)Math.Round(Math.Max(0,durationMs)));
        var value=(long)Math.Round(Math.Max(0,durationMs));
        long previous;
        do{previous=Volatile.Read(ref metric[2]);if(previous>=value)break;}
        while(Interlocked.CompareExchange(ref metric[2],value,previous)!=previous);
        if(failed)Interlocked.Increment(ref metric[3]);
    }
    /// <summary>Delta against the previous snapshot, sorted slowest first.</summary>
    public static RouteSample[] Collapse(IDictionary<string,long[]> previous,IEnumerable<KeyValuePair<string,long[]>> current,int take)
    {
        var result=new List<RouteSample>();
        foreach(var item in current)
        {
            var parts=item.Key.Split('|',2);
            if(parts.Length!=2)continue;
            var count=Interlocked.Read(ref item.Value[0]);
            var totalMs=Interlocked.Read(ref item.Value[1]);
            var maxMs=Interlocked.Read(ref item.Value[2]);
            var failures=Interlocked.Read(ref item.Value[3]);
            var hadCount=previous.TryGetValue(item.Key,out var before)?Interlocked.Read(ref before![0]):0;
            var hadTotal=before is null?0:Interlocked.Read(ref before[1]);
            var hadFailures=before is null?0:Interlocked.Read(ref before[3]);
            previous[item.Key]=new[]{count,totalMs,maxMs,failures};
            var deltaCount=count-hadCount;
            if(deltaCount<=0)continue;
            result.Add(new RouteSample(parts[0],parts[1],(int)deltaCount,
                Math.Round((totalMs-hadTotal)/(double)deltaCount,1),
                Math.Round((double)maxMs,1),
                failures-hadFailures));
        }
        return result.OrderByDescending(item=>item.AverageMs).ThenByDescending(item=>item.Count).Take(take).ToArray();
    }
}
