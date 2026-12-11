using System.Collections.Immutable;

namespace Node.Contracts.Ui;

public readonly record struct TaskHandle(Guid Id);
public sealed record SimulationOptions(int Concurrency = 3, int? TimeoutSeconds = null, int? Retries = null,
    int Speed = 0, bool AutoPrefetch = true, int? HeaderUses = null, int? DeviceUses = null)
{
    // Null keeps the host's existing policy; one claimed but unfinished row also occupies one slot.
    public int? MaxUnacknowledged { get; init; }
    // Per-start overrides. Null keeps the saved settings, so a UI that edits the pool target
    // does not have to save first.
    public bool? LowIpMode { get; init; }
    public int? LowIpPoolTarget { get; init; }
    public const int MaximumWindow = 65_536;
    public static bool IsValidWindow(int? value) => value is null or (>= 1 and <= MaximumWindow);
}

// All is a query filter, never a stored result. Codes 1..8 keep their 0.8.0 meanings.
// Codes 9..13 describe input records only. They do not represent verification attempts.
public enum ResultCategory { All = 0, Correct = 1, Incorrect = 2, Inactive = 3, Locked = 4,
    TwoFactor = 5, Missing = 6, TimedOut = 7, Other = 8, Parsed = 9, Empty = 10,
    InvalidUtf8 = 11, TooLong = 12, Skipped = 13 }

public static class ResultCategories
{
    public static bool IsValid(ResultCategory category) => (uint)category <= (uint)ResultCategory.Skipped;

    public static string Label(ResultCategory category) => category switch
    {
        ResultCategory.All => "全部",
        ResultCategory.Correct => "密码正确",
        ResultCategory.Incorrect => "密码错误",
        ResultCategory.Inactive => "未激活",
        ResultCategory.Locked => "锁定",
        ResultCategory.TwoFactor => "双重验证",
        ResultCategory.Missing => "不存在",
        ResultCategory.TimedOut => "超时",
        ResultCategory.Other => "其他",
        ResultCategory.Parsed => "解析成功未验证",
        ResultCategory.Empty => "空行",
        ResultCategory.InvalidUtf8 => "编码非法",
        ResultCategory.TooLong => "超长行",
        ResultCategory.Skipped => "已成功跳过",
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };
}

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
    // Null means the host did not report the counter, zero means a reported zero.
    // Pool counts include worker-held and idle local labels that have not exited their pool.
    public int? DevicePoolCount { get; init; }
    public int? EntryPoolCount { get; init; }
    // Claimed records without a terminal outcome. Preparation retries are cumulative this run.
    public int? InFlightCount { get; init; }
    public long? PreparationRetryCount { get; init; }
}
