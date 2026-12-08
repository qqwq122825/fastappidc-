using System.Collections.Immutable;

namespace Node.Contracts.Ui;

public readonly record struct TaskHandle(Guid Id);
public sealed record SimulationOptions(int Concurrency = 3, int TimeoutSeconds = 5, int Retries = 1,
    int Speed = 0, bool AutoPrefetch = true, int HeaderUses = 5, int DeviceUses = 29)
{
    // Null keeps the host's existing policy; one claimed but unfinished row also occupies one slot.
    public int? MaxUnacknowledged { get; init; }

    // Included source physical line number; the entry point maps the legacy 0 to 1.
    // Internal results.line still numbers from 1, so the displayed number is StartRow + line - 1.
    public int StartRow { get; init; } = 1;
    public const int MaximumWindow = 65_536;
    public static bool IsValidWindow(int? value) => value is null or (>= 1 and <= MaximumWindow);
    public static int NormalizeStartRow(int value) => value < 1 ? 1 : value;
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
/// <summary>
/// 八类验证结果计数。只统计已确定的验证结果：占位、导入分类、重试与重放都不计入，
/// 因此八类之和可能小于 HandedOff。宿主未报告时整组为 null。
/// </summary>
public sealed record VerificationCounts(long Correct, long Incorrect, long Inactive, long Locked,
    long TwoFactor, long Missing, long TimedOut, long Other)
{
    public long Total => Correct + Incorrect + Inactive + Locked + TwoFactor + Missing + TimedOut + Other;
}

public sealed record Snapshot(Guid Id, TaskPhase Phase, long Total, long HandedOff, long Committed, long Checkpoint)
{
    public long Pending => HandedOff - Committed;
    public bool IsClosed => Phase is TaskPhase.Completed or TaskPhase.Cancelled or TaskPhase.Faulted;
    // Published together with HandedOff; null means the host did not report the counters.
    public VerificationCounts? VerificationCounts { get; init; }
    // Null means the host did not report the counter, zero means a reported zero.
    // Pool counts include worker-held and idle local labels that have not exited their pool.
    public int? DevicePoolCount { get; init; }
    public int? EntryPoolCount { get; init; }
    // Claimed records without a terminal outcome. Preparation retries are cumulative this run.
    public int? InFlightCount { get; init; }
    public long? PreparationRetryCount { get; init; }
}
