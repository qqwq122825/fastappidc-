using System.Collections.Immutable;

namespace Node.Contracts.Ui;

public readonly record struct TaskHandle(Guid Id);
public sealed record SimulationOptions(int Concurrency = 3, int TimeoutSeconds = 5, int Retries = 1,
    int Speed = 0, bool AutoPrefetch = true, int HeaderUses = 5, int DeviceUses = 29);

// The eight synthetic categories retain their existing identifiers. All is a query filter only.
public enum ResultCategory { All = 0, Correct = 1, Incorrect = 2, Inactive = 3, Locked = 4,
    TwoFactor = 5, Missing = 6, TimedOut = 7, Other = 8 }

public enum TaskPhase { Preparing, Ready, Running, Paused, Draining, Completed, Cancelled, Faulted }

public sealed record PagedRows(int Page, int Size, long Total, ImmutableArray<RowView> Items);

// Counts concern this handle only. HandedOff counts all accepted records, including stop markers.
// Committed counts rows whose ordered SQLite transaction succeeded. Checkpoint is the greatest
// one-based contiguous input ordinal recorded in recovery metadata (zero before the first row).
// 0 <= Checkpoint <= Committed <= HandedOff. Pending is derived, never sampled independently.
public sealed record Snapshot(Guid Id, TaskPhase Phase, long Total, long HandedOff, long Committed, long Checkpoint)
{
    public long Pending => HandedOff - Committed;
    public bool IsClosed => Phase is TaskPhase.Completed or TaskPhase.Cancelled or TaskPhase.Faulted;
}
