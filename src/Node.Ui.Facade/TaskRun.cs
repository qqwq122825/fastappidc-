using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Node.Contracts.Ui;
using SingleProcessPreview.Contracts;

namespace Node.Ui.Facade;

/// <summary>验证一次尝试的产出。离线实现与后续实现都只通过这个接缝返回结果。</summary>
internal interface IRowVerifier
{
    SimulatedAttemptResult Verify(long line, string account, string password, int attempt, CancellationToken token);
}

/// <summary>确定性合成验证器：同一行在相同种子下结果稳定，便于自检复现。</summary>
internal sealed class SyntheticVerifier(int seed) : IRowVerifier
{
    public SimulatedAttemptResult Verify(long line, string account, string password, int attempt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var hash = Hash(line, attempt);
        // 每 37 次中一次入口故障，用于覆盖重试路径。
        if (hash % 37 == 0 && attempt <= 2) return new SimulatedAttemptResult.Retry(ReplacementAction.ReplaceIp);
        var bucket = (int)(hash % 100);
        byte category = bucket switch
        {
            < 5 => 1,   // 密码正确
            < 85 => 2,  // 密码错误
            < 90 => 3,  // 未激活
            < 94 => 4,  // 锁定
            < 97 => 5,  // 双重验证
            < 99 => 6,  // 不存在
            _ => 7      // 超时
        };
        return new SimulatedAttemptResult.Final(category);
    }

    private ulong Hash(long line, int attempt)
    {
        Span<byte> buffer = stackalloc byte[16];
        BitConverter.TryWriteBytes(buffer[..8], (ulong)seed);
        BitConverter.TryWriteBytes(buffer[8..], (ulong)line * 2654435761UL + (ulong)attempt);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(buffer, digest);
        return BitConverter.ToUInt64(digest[..8]);
    }
}

internal enum SourceKind : byte { Verify, Empty, InvalidUtf8, TooLong }

internal readonly record struct SourceRow(SourceKind Kind, string Account, string Password, long Offset, long Length);

/// <summary>已解析的输入文档。解析阶段不落库，行在取得终态后一次交接。</summary>
internal sealed class SourceDocument(Guid id, Guid owner, string name, ImmutableArray<SourceRow> rows)
{
    internal Guid Id { get; } = id;
    internal Guid Owner { get; } = owner;
    internal string Name { get; } = name;
    internal ImmutableArray<SourceRow> Rows { get; } = rows;
    internal string DatabasePath { get; set; } = "";
}

/// <summary>
/// 单任务运行体：N 个 Worker 各自准备设备与公共头，就绪后领号，取得终态后交接并归还用途。
/// 暂停只关领号；停止先冻结占位再排空写入；结算只在后台进行，不占用 UI 线程。
/// </summary>
internal sealed class TaskRun : IAsyncDisposable
{
    internal const long MaximumLineBytes = 1024 * 1024;

    private readonly AdmissionGate gate;
    private readonly OrderedResultSink sink;
    private readonly SimulatedDevicePool devices;
    private readonly SimulatedEntryPool entries;
    private readonly ResultsReader reader;
    private readonly IRowVerifier verifier;
    private readonly SourceDocument source;
    private readonly SourceRow[] rows;
    internal long FirstSourceLine { get; }
    private readonly SimulationOptions options;
    private readonly CancellationTokenSource cancellation = new();
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> workers = [];
    private readonly object phaseSync = new();
    private TaskPhase phase = TaskPhase.Preparing;
    private bool sinkDisposed;
    private long preparationRetries;
    private long attemptCount;
    private long entrySwitches;
    private long inFlight;
    private string latestIssue = "";

    internal TaskRun(SourceDocument source, SimulationOptions options, IRowVerifier verifier, string databasePath)
    {
        this.source = source;
        this.options = options;
        this.verifier = verifier;
        Id = Guid.NewGuid();
        Owner = source.Owner;
        source.DatabasePath = databasePath;
        // 起点按源文件物理行号，包含指定行；前导行不造行、不补写跳过。
        FirstSourceLine = SimulationOptions.NormalizeStartRow(options.StartRow);
        var skip = (int)Math.Min(FirstSourceLine - 1, source.Rows.Length);
        rows = source.Rows.Skip(skip).ToArray();
        Total = rows.Length;

        // 窗口与并发解耦：显式配置就尊重它；未配置取 max(2048, 2×并发)。
        // 实际 Worker 数取 min(并发, 窗口)，避免多出来的 Worker 先备资源再等窗口。
        var window = options.MaxUnacknowledged ?? Math.Max(2048, options.Concurrency * 2);
        WorkerCount = Math.Min(Math.Max(1, options.Concurrency), window);
        gate = new AdmissionGate(Id, Total, window);
        var writer = new ResultsWriter(databasePath);
        var batch = Math.Min(1024, window);
        sink = new OrderedResultSink(Id, writer, through => gate.Acknowledge(new OrderedAcknowledgement(Id, through)), batch, window);
        reader = new ResultsReader(databasePath);
        devices = new SimulatedDevicePool(
            Math.Max(2, options.Concurrency + 1),
            Math.Max(1, options.DeviceUses),
            Math.Max(0, options.Speed));
        entries = new SimulatedEntryPool(Math.Max(2, options.Concurrency), 60_000);
    }

    internal Guid Id { get; }
    internal Guid Owner { get; }
    internal long Total { get; }
    internal int WorkerCount { get; }
    internal string DatabasePath => source.DatabasePath;
    internal SourceDocument Source => source;
    internal long Checkpoint => sink.Checkpoint;

    internal void Start()
    {
        phase = TaskPhase.Ready;
        var count = WorkerCount;
        for (var worker = 1; worker <= count; worker++)
        {
            var id = worker;
            workers.Add(Task.Run(() => WorkerAsync(id, cancellation.Token)));
        }
        _ = Task.Run(SuperviseAsync);
    }

    private async Task SuperviseAsync()
    {
        try
        {
            phase = TaskPhase.Running;
            await Task.WhenAll(workers).ConfigureAwait(false);
            if (gate.IsStopped)
            {
                Phase = TaskPhase.Cancelled;
                HandOffPlaceholders(gate.Stop());
            }
            else
            {
                Phase = TaskPhase.Draining;
                await sink.CompleteAsync(gate.LastClaimed).ConfigureAwait(false);
                Phase = TaskPhase.Completed;
            }
        }
        catch (Exception error)
        {
            latestIssue = error.Message;
            Phase = TaskPhase.Faulted;
        }
        finally
        {
            finished.TrySetResult();
        }
    }

    private TaskPhase Phase
    {
        get { lock (phaseSync) return phase; }
        set { lock (phaseSync) phase = value; }
    }

    private long Now => (long)(Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);

    private async Task WorkerAsync(int workerId, CancellationToken token)
    {
        IDeviceLease? device = null;
        SimulatedHeaderBudget? budget = null;
        SimulatedProxyLease? entry = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (gate.IsStopped || Phase is TaskPhase.Cancelled or TaskPhase.Faulted) return;

                if (device is null)
                {
                    device = devices.TryRent(workerId, Now);
                    if (device is null) { await Task.Delay(2, token).ConfigureAwait(false); continue; }
                    budget = new SimulatedHeaderBudget(device.Label, Math.Max(1, options.HeaderUses));
                }
                if (devices.Prepare(device, Now) != SimulatedPreparation.Ready)
                {
                    if (device is SimulatedDeviceLease lease) lease.Discard();
                    device = null;
                    budget = null;
                    Interlocked.Increment(ref preparationRetries);
                    continue;
                }
                if (entry is null || !entry.CanUse(Now)) entry = entries.Issue(Now);

                var readiness = new WorkerReadiness(gate.RunId, workerId, gate.IssueGeneration(), PreparationStep.Ready);
                var decision = gate.TryClaim(readiness, out var claim);
                if (decision != AdmissionDecision.Claimed)
                {
                    if (decision is AdmissionDecision.Exhausted or AdmissionDecision.Stopped) return;
                    if (decision is AdmissionDecision.WindowFull) await Task.Delay(1, token).ConfigureAwait(false);
                    else await Task.Delay(2, token).ConfigureAwait(false);
                    continue;
                }

                Interlocked.Increment(ref inFlight);
                try
                {
                    var row = rows[(int)(claim.Number - 1)];
                    var category = await ResolveAsync(claim, row, token).ConfigureAwait(false);
                    if (!gate.TryConclude(claim, category, out var delivery) || delivery is null) continue;
                    device.BeginUse(claim);
                    var receipt = sink.HandOff(delivery, Detail(row, claim.Number, category));
                    device.CompleteUse(delivery, receipt);
                    budget?.BeginAttempt();
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            latestIssue = error.Message;
        }
        finally
        {
            if (device is not null) devices.Release(device);
        }
    }

    private async Task<byte> ResolveAsync(RowClaim claim, SourceRow row, CancellationToken token)
    {
        // 解析阶段已确定终态的行不进入验证，也不消耗设备用途。
        var preset = row.Kind switch
        {
            SourceKind.Empty => (byte)10,
            SourceKind.InvalidUtf8 => (byte)11,
            SourceKind.TooLong => (byte)12,
            _ => (byte)0
        };
        if (preset != 0) return preset;

        for (var attempt = 1; ; attempt++)
        {
            Interlocked.Increment(ref attemptCount);
            var result = verifier.Verify(claim.Number, row.Account, row.Password, attempt, token);
            switch (result)
            {
                case SimulatedAttemptResult.Final final:
                    return final.Category;
                case SimulatedAttemptResult.Retry retry when attempt <= Math.Max(0, options.Retries):
                    if (retry.Action is ReplacementAction.ReplaceIp or ReplacementAction.ReplaceIpAndDevice)
                        Interlocked.Increment(ref entrySwitches);
                    await Task.Delay(Math.Clamp(options.Speed, 0, 50), token).ConfigureAwait(false);
                    continue;
                case SimulatedAttemptResult.Retry:
                    return 7; // 重试用尽计为超时
                default:
                    return 8;
            }
        }
    }

    private static RowDetail Detail(SourceRow row, long line, byte category) => new(
        Account: row.Kind == SourceKind.Empty || row.Kind == SourceKind.InvalidUtf8 || row.Kind == SourceKind.TooLong
            ? null : row.Account,
        Password: row.Kind == SourceKind.Empty || row.Kind == SourceKind.InvalidUtf8 || row.Kind == SourceKind.TooLong
            ? null : row.Password,
        Category: category,
        ElapsedMs: 0,
        TimeoutCount: category == 7 ? 1 : 0,
        AttemptCount: 1,
        EntrySwitchCount: 0,
        DeviceUsed: category >= 9 ? 0 : 1,
        DeviceLimit: category >= 9 ? 0 : Math.Max(1, 1),
        SourceOffset: row.Offset,
        SourceLength: row.Length);

    internal Snapshot Snapshot()
    {
        var exits = devices.ExitCounts;
        return new Snapshot(Id, Phase, Total, sink.HandedOff, sink.Committed, sink.Checkpoint)
        {
            VerificationCounts = sink.VerificationCounts(),
            DevicePoolCount = devices.PoolSize - (int)exits.Retired - (int)exits.Discarded - (int)exits.Invalidated,
            EntryPoolCount = entries.Target,
            InFlightCount = (int)Interlocked.Read(ref inFlight),
            PreparationRetryCount = Interlocked.Read(ref preparationRetries)
        };
    }

    internal int[] Counts() => reader.Counts(sink.Checkpoint);

    internal PagedRows Page(ResultCategory category, int page, int size) =>
        reader.Page(sink.Checkpoint, FirstSourceLine, category, page, size);

    internal ImmutableArray<RowView> Recent(ResultCategory category, int limit) =>
        reader.Recent(sink.Checkpoint, FirstSourceLine, category, limit);

    internal ImmutableArray<RowView> Search(ResultCategory category, string query, int limit) =>
        reader.Search(sink.Checkpoint, FirstSourceLine, category, query, limit);

    internal Task<long> ExportAsync(ResultCategory category, Stream output, CancellationToken token, IProgress<long>? progress) =>
        reader.ExportAsync(sink.Checkpoint, FirstSourceLine, category, output, token, progress);

    internal void Pause(bool paused)
    {
        if (paused) gate.Pause(); else gate.Resume();
    }

    internal void Stop()
    {
        if (Phase is TaskPhase.Completed or TaskPhase.Cancelled or TaskPhase.Faulted) return;
        phase = TaskPhase.Cancelled;
        HandOffPlaceholders(gate.Stop());
        cancellation.Cancel();
    }

    /// <summary>停止兜底：已知解析终态的行保留其分类，其余按“未验证”占位。</summary>
    private void HandOffPlaceholders(StopBoundary boundary)
    {
        foreach (var placeholder in boundary.Placeholders)
        {
            var index = (int)(placeholder.Claim.Number - 1);
            if (index < 0 || index >= rows.Length) continue;
            var row = rows[index];
            var category = row.Kind switch
            {
                SourceKind.Empty => (byte)10,
                SourceKind.InvalidUtf8 => (byte)11,
                SourceKind.TooLong => (byte)12,
                _ => (byte)0
            };
            sink.HandOff(placeholder, Detail(row, placeholder.Claim.Number, category));
        }
    }

    internal Task WaitAsync() => finished.Task;

    public async ValueTask DisposeAsync()
    {
        try { cancellation.Cancel(); } catch { }
        if (!sinkDisposed) { sinkDisposed = true; try { await sink.DisposeAsync().ConfigureAwait(false); } catch { } }
        cancellation.Dispose();
    }
}
