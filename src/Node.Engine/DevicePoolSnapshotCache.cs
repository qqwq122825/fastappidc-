using System.Diagnostics;
using Node.Contracts;
namespace Node.Engine;

/// <summary>Display-only immutable snapshots. No worker, refresh callback, monitor,
/// IO or per-reader task. The existing task publication path pushes its counters.</summary>
public sealed class DevicePoolSnapshotCache(int staleAfterMs=3000)
{
    private sealed record Published(DevicePoolStatus Value,long At,DateTimeOffset Utc);
    private Published? published;
    public void Publish(DevicePoolStatus value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Volatile.Write(ref published,new(value,Stopwatch.GetTimestamp(),DateTimeOffset.UtcNow));
    }
    public DevicePoolStatus Read()
    {
        var current=Volatile.Read(ref published);
        if(current is null)return new(){HasSnapshot=false,SnapshotState="NotPublished",SnapshotScope="TaskRuntime"};
        var age=Stopwatch.GetElapsedTime(current.At).TotalMilliseconds;var stale=age>=staleAfterMs;
        return current.Value with{HasSnapshot=true,SnapshotUtc=current.Utc,SnapshotAgeMs=age,SnapshotStale=stale,SnapshotRefreshPending=false,SnapshotErrorKind="",SnapshotState=stale?"Stale":"Available",SnapshotScope="TaskRuntime"};
    }
}
