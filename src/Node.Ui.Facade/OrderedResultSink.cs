using System.Collections.Immutable;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Node.Contracts.Ui;
using SingleProcessPreview.Contracts;

namespace Node.Ui.Facade;

/// <summary>一行的完整落库载荷（不含任何外部诊断文本）。</summary>
internal readonly record struct RowDetail(
    string? Account, string? Password, int Category,
    long ElapsedMs, int TimeoutCount, int AttemptCount, int EntrySwitchCount,
    int DeviceUsed, int DeviceLimit, long SourceOffset, long SourceLength, int ReasonCode = -1)
{
    internal static RowDetail For(RowDelivery delivery, long line) => delivery switch
    {
        ClassifiedRow classified => new(null, null, classified.Category, 0, 0, 1, 0, 0, 0, 0, 1),
        _ => new(null, null, 0, 0, 0, 1, 0, 0, 0, 0, 1)
    };
}

/// <summary>
/// 单写入者。按连续行号批量提交；同一事务内写入结果行、显示计数并推进 checkpoint。
/// 只有提交成功才推进 committed/checkpoint 并向外确认开窗。
/// </summary>
internal sealed class ResultsWriter : IDisposable
{
    private readonly SqliteConnection connection;

    internal ResultsWriter(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 2
        }.ToString());
        connection.Open();
        Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=1000;");
        var script = ReadScript();
        connection.CreateCommand().Apply(command => command.CommandText = script).ExecuteNonQuery();
    }

    private static string ReadScript()
    {
        using var stream = typeof(ResultsWriter).Assembly
            .GetManifestResourceStream("Node.Ui.Facade.OfflineResults.v2.sql")
            ?? throw new InvalidOperationException("缺少建库脚本资源。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void Execute(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>写入一段连续行；返回最后提交的行号（失败则抛出，不推进）。</summary>
    internal long Commit(ImmutableArray<(RowDelivery Delivery, RowDetail Detail)> batch, long fromLine)
    {
        if (batch.IsDefaultOrEmpty) return fromLine - 1;
        using var transaction = connection.BeginTransaction();
        try
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                "INSERT INTO results(line,account,password,result,stage,http,ec,hsc,au,code,simulated,elapsed_ms,srp_us," +
                "timeout_count,source_offset,source_length,device_used,device_limit,error_offset,reason_code,proxy_id," +
                "device_id,debug_reason,debug_timeout,apple_raw_reason) " +
                "VALUES($line,$account,$password,$result,NULL,NULL,NULL,NULL,NULL,NULL,1,$elapsed,NULL,$timeouts," +
                "$offset,$length,$used,$limit,NULL,$reason,NULL,NULL,NULL,NULL,NULL)";
            var p = insert.Parameters;
            p.Add("$line", SqliteType.Integer); p.Add("$account", SqliteType.Text); p.Add("$password", SqliteType.Text);
            p.Add("$result", SqliteType.Integer); p.Add("$elapsed", SqliteType.Integer); p.Add("$timeouts", SqliteType.Integer);
            p.Add("$offset", SqliteType.Integer); p.Add("$length", SqliteType.Integer); p.Add("$used", SqliteType.Integer);
            p.Add("$limit", SqliteType.Integer); p.Add("$reason", SqliteType.Integer);
            insert.Prepare();

            using var counts = connection.CreateCommand();
            counts.Transaction = transaction;
            counts.CommandText =
                "INSERT INTO result_view_counts(line,attempt_count,entry_switch_count) VALUES($line,$attempts,$switches)";
            var c = counts.Parameters;
            c.Add("$line", SqliteType.Integer); c.Add("$attempts", SqliteType.Integer); c.Add("$switches", SqliteType.Integer);
            counts.Prepare();

            long through = fromLine - 1;
            foreach (var (delivery, detail) in batch)
            {
                var line = delivery.Claim.Number;
                p["$line"].Value = line;
                p["$account"].Value = (object?)detail.Account ?? DBNull.Value;
                p["$password"].Value = (object?)detail.Password ?? DBNull.Value;
                p["$result"].Value = detail.Category;
                p["$elapsed"].Value = detail.ElapsedMs;
                p["$timeouts"].Value = detail.TimeoutCount;
                p["$offset"].Value = detail.SourceOffset;
                p["$length"].Value = detail.SourceLength <= 0 ? 1 : detail.SourceLength;
                p["$used"].Value = detail.DeviceUsed;
                p["$limit"].Value = detail.DeviceLimit < detail.DeviceUsed ? detail.DeviceUsed : detail.DeviceLimit;
                p["$reason"].Value = detail.Category switch
                {
                    0 => 0,
                    >= 1 and <= 8 => detail.Category,
                    _ => (object)DBNull.Value
                };
                insert.ExecuteNonQuery();

                c["$line"].Value = line;
                c["$attempts"].Value = detail.AttemptCount < 0 ? 0 : detail.AttemptCount;
                c["$switches"].Value = detail.EntrySwitchCount < 0 ? 0 : detail.EntrySwitchCount;
                counts.ExecuteNonQuery();
                through = line;
            }

            using var bump = connection.CreateCommand();
            bump.Transaction = transaction;
            bump.CommandText = "UPDATE checkpoint SET through_line=$through WHERE singleton=1";
            bump.Parameters.AddWithValue("$through", through);
            bump.ExecuteNonQuery();

            transaction.Commit();
            return through;
        }
        catch
        {
            try { transaction.Rollback(); } catch { }
            throw;
        }
    }

    public void Dispose() => connection.Dispose();
}

/// <summary>
/// 有序交接器。Worker 交接即走，不等待前序行、磁盘或 UI 回调；
/// 前冲空间由闸门按“已持久确认前缀”控制，交接本身不开窗。
/// </summary>
internal sealed class OrderedResultSink : IOrderedResultSink, IAsyncDisposable
{
    private readonly object sync = new();
    private readonly SortedDictionary<long, (RowDelivery Delivery, RowDetail Detail)> pending = [];
    private readonly Channel<bool> wake = Channel.CreateUnbounded<bool>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ResultsWriter writer;
    private readonly Guid runId;
    private readonly int batchSize;
    private readonly int window;
    private readonly Action<long> onCommitted;
    private readonly Task pump;
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long nextToWrite = 1;
    private readonly long[] verification = new long[9];
    private long handedOff;
    private long committed;
    private long checkpoint;
    private long? finalExpected;
    private Exception? fault;
    private bool disposed;

    internal OrderedResultSink(Guid runId, ResultsWriter writer, Action<long> onCommitted, int batchSize = 1024, int window = 2048)
    {
        this.runId = runId;
        this.writer = writer;
        this.onCommitted = onCommitted;
        this.batchSize = Math.Clamp(batchSize, 1, 4096);
        this.window = Math.Max(1, window);
        pump = Task.Run(PumpAsync);
    }

    internal long HandedOff { get { lock (sync) return handedOff; } }
    internal long Committed { get { lock (sync) return committed; } }
    internal long Checkpoint { get { lock (sync) return checkpoint; } }

    internal VerificationCounts VerificationCounts()
    {
        lock (sync)
        {
            return new VerificationCounts(verification[1], verification[2], verification[3], verification[4],
                verification[5], verification[6], verification[7], verification[8]);
        }
    }
    internal Exception? Fault { get { lock (sync) return fault; } }

    public HandoffReceipt HandOff(RowDelivery row) => HandOff(row, RowDetail.For(row, row.Claim.Number));

    internal HandoffReceipt HandOff(RowDelivery row, RowDetail detail)
    {
        if (row.Claim.RunId != runId) throw new InvalidOperationException("交接来自其他任务。");
        lock (sync)
        {
            if (fault is not null) throw new InvalidOperationException("写入已失败。", fault);
            if (disposed) throw new ObjectDisposedException(nameof(OrderedResultSink));
            var line = row.Claim.Number;
            if (line < nextToWrite)
            {
                // 已提交的重复交接：幂等接受，不再计入待处理。
                return new HandoffReceipt(runId, line);
            }
            if (pending.TryGetValue(line, out var existing))
            {
                if (existing.Delivery.GetType() != row.GetType())
                    throw new InvalidOperationException($"行 {line} 已交接不同结果。");
                if (existing.Delivery is ClassifiedRow a && row is ClassifiedRow b && a.Category != b.Category)
                    throw new InvalidOperationException($"行 {line} 已交接不同分类。");
                return new HandoffReceipt(runId, line);
            }
            pending[line] = (row, detail);
            if (line > handedOff) handedOff = line;
            // 只统计已确定的验证结果：占位、导入分类、重试与重放都不计入。
            if (row is ClassifiedRow classified && classified.Category is >= 1 and <= 8)
                verification[classified.Category]++;
        }
        wake.Writer.TryWrite(true);
        return new HandoffReceipt(runId, row.Claim.Number);
    }

    public async ValueTask CompleteAsync(long lastClaimedNumber)
    {
        lock (sync)
        {
            if (finalExpected is null) finalExpected = lastClaimedNumber;
            else if (lastClaimedNumber > finalExpected) finalExpected = lastClaimedNumber;
        }
        wake.Writer.TryWrite(true);
        await completion.Task.ConfigureAwait(false);
    }

    /// <summary>停止兜底：为尚未交接的已领取行补占位。</summary>
    internal void HandOffPlaceholders(StopBoundary boundary)
    {
        foreach (var placeholder in boundary.Placeholders) HandOff(placeholder);
    }

    private async Task PumpAsync()
    {
        try
        {
            while (await wake.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (wake.Reader.TryRead(out _)) { }
                // 凑批：连续可写达到 batchSize 立即提交；否则最多等 100 毫秒，
                // 收尾（已收到最后一行）立即提交尾批。内存里等批，不开着事务等。
                var waited = System.Diagnostics.Stopwatch.StartNew();
                while (true)
                {
                    Drain();
                    long expectedNow;
                    lock (sync) expectedNow = finalExpected ?? -1;
                    if (expectedNow >= 0 && Volatile.Read(ref committed) >= expectedNow)
                    {
                        completion.TrySetResult();
                        return;
                    }
                    if (batchSize <= 1) break;
                    int contiguous, held;
                    lock (sync) { held = pending.Count; contiguous = held == 0 ? 0 : CountContiguousLocked(); }
                    if (contiguous >= batchSize) continue;
                    // 窗口已满：不会再有新行进入，直接提交，不等凑批。
                    if (held >= window) break;
                    if (expectedNow >= 0 && contiguous > 0 && !MissingNextLocked()) break;
                    if (waited.ElapsedMilliseconds >= 100) break;
                    await Task.Delay(10).ConfigureAwait(false);
                }
                long? expected;
                lock (sync) expected = finalExpected;
                if (expected is long target)
                {
                    if (Volatile.Read(ref committed) >= target) { completion.TrySetResult(); return; }
                    bool missing;
                    lock (sync) missing = !pending.ContainsKey(nextToWrite);
                    if (missing)
                    {
                        var error = new InvalidOperationException($"交接缺口：行 {nextToWrite} 未交付。");
                        lock (sync) fault = error;
                        completion.TrySetException(error);
                        return;
                    }
                }
            }
        }
        catch (Exception error)
        {
            lock (sync) fault = error;
            completion.TrySetException(error);
        }
    }

    private int CountContiguousLocked()
    {
        var line = nextToWrite;
        var count = 0;
        while (pending.ContainsKey(line)) { count++; line++; }
        return count;
    }

    private bool MissingNextLocked() => !pending.ContainsKey(nextToWrite);

    private void Drain()
    {
        while (true)
        {
            ImmutableArray<(RowDelivery, RowDetail)> batch;
            long from;
            lock (sync)
            {
                if (fault is not null) return;
                if (!pending.ContainsKey(nextToWrite)) return;
                from = nextToWrite;
                var builder = ImmutableArray.CreateBuilder<(RowDelivery, RowDetail)>();
                while (builder.Count < batchSize && pending.TryGetValue(from, out var item))
                {
                    builder.Add(item);
                    from++;
                }
                batch = builder.ToImmutable();
                for (var line = nextToWrite; line < from; line++) pending.Remove(line);
            }
            if (batch.IsDefaultOrEmpty) return;
            try
            {
                var through = writer.Commit(batch, from - batch.Length);
                lock (sync)
                {
                    committed = through;
                    // 连续前缀：checkpoint 与 committed 同步推进（批次边界即恢复点）。
                    checkpoint = through;
                    nextToWrite = through + 1;
                }
                onCommitted(through);
            }
            catch (Exception error)
            {
                lock (sync)
                {
                    fault = error;
                    foreach (var (delivery, detail) in batch) pending[delivery.Claim.Number] = (delivery, detail);
                }
                throw;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        bool shouldComplete;
        lock (sync) { shouldComplete = finalExpected is null; }
        if (shouldComplete)
        {
            long last;
            lock (sync) last = handedOff;
            try { await CompleteAsync(last).ConfigureAwait(false); } catch { }
        }
        lock (sync) disposed = true;
        wake.Writer.TryComplete();
        try { await pump.ConfigureAwait(false); } catch { }
        writer.Dispose();
    }
}

internal static class SqliteCommandExtensions
{
    internal static SqliteCommand Apply(this SqliteCommand command, Action<SqliteCommand> apply) { apply(command); return command; }
}
