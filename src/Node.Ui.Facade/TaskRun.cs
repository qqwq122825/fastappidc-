using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using Node.Contracts.Ui;
using SingleProcessPreview.Contracts;

namespace Node.Ui.Facade;

/// <summary>验证一次尝试的产出。后续实现只通过这个接缝返回结果。</summary>
internal interface IRowVerifier
{
    SimulatedAttemptResult Verify(long line, string account, string password, int attempt, CancellationToken token);
}

/// <summary>确定性验证器：同一行在相同种子下结果稳定，便于自检复现。</summary>
internal sealed class SyntheticVerifier(int seed) : IRowVerifier
{
    public SimulatedAttemptResult Verify(long line, string account, string password, int attempt, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var hash = Hash(line, attempt);
        if (hash % 37 == 0 && attempt <= 2) return new SimulatedAttemptResult.Retry(ReplacementAction.ReplaceIp);
        var bucket = (int)(hash % 100);
        byte category = bucket switch
        {
            < 5 => 1,
            < 85 => 2,
            < 90 => 3,
            < 94 => 4,
            < 97 => 5,
            < 99 => 6,
            _ => 7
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

/// <summary>已选定的输入来源。行内容不缓存，按需顺序读取。</summary>
internal sealed class SourceDocument(Guid id, Guid owner, string name, string path, long sizeBytes)
{
    internal Guid Id { get; } = id;
    internal Guid Owner { get; } = owner;
    internal string Name { get; } = name;
    internal string Path { get; } = path;
    internal long SizeBytes { get; } = sizeBytes;
    /// <summary>统计到的物理行数；0 表示尚未统计。</summary>
    internal long TotalLines { get; set; }
    internal string DatabasePath { get; set; } = "";
}

/// <summary>
/// 单任务运行体：读取器顺序产出源行，Worker 准备资源后领号、按号取行、取得终态后交接。
/// 行内容只在窗口内驻留，因此输入规模不受内存限制。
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
    private readonly SimulationOptions options;
    private readonly CancellationTokenSource cancellation = new();
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<Task> workers = [];
    private readonly Dictionary<long, SourceRow> pendingRows = [];
    private readonly object rowSync = new();
    private readonly SemaphoreSlim rowWindow;
    private readonly object phaseSync = new();
    private TaskPhase phase = TaskPhase.Preparing;
    private bool readerDone;
    private Exception? readerError;
    private bool sinkDisposed;
    private long total;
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
        FirstSourceLine = SimulationOptions.NormalizeStartRow(options.StartRow);

        var window = options.MaxUnacknowledged ?? Math.Max(2048, options.Concurrency * 2);
        WorkerCount = Math.Min(Math.Max(1, options.Concurrency), window);
        rowWindow = new SemaphoreSlim(window, window);
        gate = new AdmissionGate(Id, 0, window);
        var writer = new ResultsWriter(databasePath);
        sink = new OrderedResultSink(Id, writer, through => gate.Acknowledge(new OrderedAcknowledgement(Id, through)),
            Math.Min(1024, window), window);
        reader = new ResultsReader(databasePath);
        devices = new SimulatedDevicePool(Math.Max(2, options.Concurrency + 1), Math.Max(1, options.DeviceUses),
            Math.Max(0, options.Speed));
        entries = new SimulatedEntryPool(Math.Max(2, options.Concurrency), 60_000);
    }

    internal Guid Id { get; }
    internal Guid Owner { get; }
    internal long FirstSourceLine { get; }
    internal int WorkerCount { get; }
    internal long Total => Interlocked.Read(ref total);
    internal string DatabasePath => source.DatabasePath;
    internal SourceDocument Source => source;
    internal long Checkpoint => sink.Checkpoint;

    /// <summary>统计完成后设定可处理行数（跳过起点前的物理行）。</summary>
    internal void ObserveTotal(long lines)
    {
        var usable = Math.Max(0, lines - (FirstSourceLine - 1));
        Interlocked.Exchange(ref total, usable);
        gate.SetTotal(usable);
    }

    internal void Start()
    {
        phase = TaskPhase.Preparing;
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        try
        {
            var token = cancellation.Token;
            // 行数未知时先统计；只数换行符，多 GB 输入为线性扫描。
            if (Total == 0)
            {
                var lines = await Task.Run(() => SourceStream.CountLines(source.Path, token), token).ConfigureAwait(false);
                source.TotalLines = lines;
                var usable = Math.Max(0, lines - (FirstSourceLine - 1));
                Interlocked.Exchange(ref total, usable);
                gate.SetTotal(usable);
            }
            phase = TaskPhase.Running;
            _ = Task.Run(() => ReadRows(token), token);
            for (var worker = 1; worker <= WorkerCount; worker++)
            {
                var id = worker;
                workers.Add(Task.Run(() => WorkerAsync(id, token), token));
            }
            await Task.WhenAll(workers).ConfigureAwait(false);
            if (gate.IsStopped)
            {
                Phase = TaskPhase.Cancelled;
                gate.Stop();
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

    /// <summary>顺序产出源行到窗口缓冲；缓冲满时等待消费。</summary>
    private void ReadRows(CancellationToken token)
    {
        try
        {
            using var stream = new SourceStream(source.Path, FirstSourceLine);
            stream.SkipToStart(token);
            var limit = Total;
            while (!token.IsCancellationRequested)
            {
                rowWindow.Wait(token);
                if (!stream.TryReadNext(token, out var row))
                {
                    rowWindow.Release();
                    break;
                }
                var number = stream.CurrentLine - 1 - (FirstSourceLine - 1);
                if (number < 1) { rowWindow.Release(); continue; }
                lock (rowSync)
                {
                    pendingRows[number] = row;
                    Monitor.PulseAll(rowSync);
                }
                if (limit > 0 && number >= limit) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            lock (rowSync) { readerError = error; Monitor.PulseAll(rowSync); }
        }
        finally
        {
            lock (rowSync) { readerDone = true; Monitor.PulseAll(rowSync); }
        }
    }

    private SourceRow TakeRow(long number, CancellationToken token)
    {
        lock (rowSync)
        {
            while (true)
            {
                if (pendingRows.TryGetValue(number, out var row))
                {
                    pendingRows.Remove(number);
                    rowWindow.Release();
                    return row;
                }
                if (readerError is not null) throw new InvalidOperationException("读取源文件失败。", readerError);
                if (readerDone) throw new InvalidOperationException($"源行 {number} 未能读取。");
                token.ThrowIfCancellationRequested();
                Monitor.Wait(rowSync, 200);
            }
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
                    device = null; budget = null;
                    Interlocked.Increment(ref preparationRetries);
                    continue;
                }

                var readiness = new WorkerReadiness(gate.RunId, workerId, gate.IssueGeneration(), PreparationStep.Ready);
                var decision = gate.TryClaim(readiness, out var claim);
                if (decision != AdmissionDecision.Claimed)
                {
                    if (decision is AdmissionDecision.Exhausted or AdmissionDecision.Stopped) return;
                    await Task.Delay(decision is AdmissionDecision.WindowFull ? 1 : 2, token).ConfigureAwait(false);
                    continue;
                }

                Interlocked.Increment(ref inFlight);
                var row = default(SourceRow);
                var taken = false;
                var resolved = false;
                try
                {
                    row = TakeRow(claim.Number, token);
                    taken = true;
                    var category = await ResolveAsync(claim, row, token).ConfigureAwait(false);
                    resolved = true;
                    if (!gate.TryConclude(claim, category, out var delivery) || delivery is null) continue;
                    device.BeginUse(claim);
                    var receipt = sink.HandOff(delivery, Detail(row, claim.Number, category));
                    device.CompleteUse(delivery, receipt);
                    budget?.BeginAttempt();
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                    // 已取得行但未出结论：由持行者补占位，避免无凭据行被写成结果 0。
                    if (taken && !resolved && gate.TryMarkAbandoned(claim))
                    {
                        var category = row.Kind switch
                        {
                            SourceKind.Empty => (byte)10,
                            SourceKind.InvalidUtf8 => (byte)11,
                            SourceKind.TooLong => (byte)12,
                            _ => (byte)0
                        };
                        sink.HandOff(new StoppedWithoutResult(claim), Detail(row, claim.Number, category));
                    }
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
                    return 7;
                default:
                    return 8;
            }
        }
    }

    private static RowDetail Detail(SourceRow row, long line, byte category) => new(
        Account: row.Kind is SourceKind.Empty or SourceKind.InvalidUtf8 or SourceKind.TooLong ? null : row.Account,
        Password: row.Kind is SourceKind.Empty or SourceKind.InvalidUtf8 or SourceKind.TooLong ? null : row.Password,
        Category: category,
        ElapsedMs: 0,
        TimeoutCount: category == 7 ? 1 : 0,
        AttemptCount: 1,
        EntrySwitchCount: 0,
        DeviceUsed: category >= 9 ? 0 : 1,
        DeviceLimit: category >= 9 ? 0 : 1,
        SourceOffset: row.Offset,
        SourceLength: row.Length);

    internal Snapshot Snapshot()
    {
        var exits = devices.ExitCounts;
        var pool = devices.PoolSize - (int)(exits.Retired + exits.Discarded + exits.Invalidated);
        return new Snapshot(Id, Phase, Total, sink.HandedOff, sink.Committed, sink.Checkpoint)
        {
            VerificationCounts = sink.VerificationCounts(),
            DevicePoolCount = Math.Max(0, pool),
            EntryPoolCount = entries.Target,
            InFlightCount = (int)Interlocked.Read(ref inFlight),
            PreparationRetryCount = Interlocked.Read(ref preparationRetries)
        };
    }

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
        gate.Stop();
        cancellation.Cancel();
    }

    internal Task WaitAsync() => finished.Task;

    public async ValueTask DisposeAsync()
    {
        try { cancellation.Cancel(); } catch { }
        if (!sinkDisposed)
        {
            sinkDisposed = true;
            try { await sink.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        rowWindow.Dispose();
        cancellation.Dispose();
    }
}
