using System.Runtime.InteropServices;

namespace SingleProcessPreview;

internal readonly record struct StoredOutcome(int Number, int Category, int Retries, int Milliseconds)
{
    internal int TimeoutCount { get; init; }
    internal int Unavailable503Count { get; init; }
    internal bool Final503 { get; init; }
    internal int IngressFaultCount { get; init; }
    internal bool FinalIngressFault { get; init; }
    internal int DeviceLabel { get; init; }
    internal int DeviceUseCount { get; init; }
}

internal readonly record struct StoredDetailTotals(long Rows, long Retries, long TimeoutEvents,
    long FinalTimeouts, long Unavailable503Events, long Final503s, long IngressFaultEvents,
    long FinalIngressFaults, long KnownDeviceRows, long MaxDeviceUses);

// One private database per synthetic run. Only numeric facts from the local model cross this boundary.
// A batch owns its transaction and the one prepared insert until COMMIT or ROLLBACK.
internal sealed partial class SimulationStore : IDisposable
{
    private const int ReadOnly = 1, ReadWrite = 2, Row = 100, Done = 101;
    private readonly Lock owner = new();
    private readonly int total;
    private nint db, insert;
    private long committed;
    private bool finished, poisoned;
    internal string FilePath { get; }
    internal long Committed => Interlocked.Read(ref committed);

    internal SimulationStore(string directory, int total)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (total is < 1 or > 10_000_000) throw new ArgumentOutOfRangeException(nameof(total));
        this.total = total;
        using var setup = DebugTrace.Measure("sqlite.create");
        var root = Directory.CreateDirectory(directory);
        FilePath = Path.Combine(root.FullName, $"simulation-{Guid.NewGuid():N}.db");
        // Reserve a brand new name. SQLite is never granted CREATE on the supplied path.
        using (new FileStream(FilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        try
        {
            db = Open(FilePath, ReadWrite);
            using var schema = DebugTrace.Measure("sqlite.schema");
            // A live desktop search has its own read snapshot. Prefer WAL so it cannot pin
            // the writer behind a long read. Restricted filesystems retain terminal-only lookup.
            if (!TryEnableWal(db)) DebugTrace.Mark("sqlite.search.after.finish.only");
            Exec(db, "PRAGMA synchronous=FULL; PRAGMA cache_size=-8192;");
            Exec(db, FormattableString.Invariant($"""
                BEGIN IMMEDIATE;
                CREATE TABLE SimulationMeta(
                    Id INTEGER PRIMARY KEY CHECK(Id=1),
                    Total INTEGER NOT NULL,
                    State INTEGER NOT NULL CHECK(State IN (0,1,2)));
                INSERT INTO SimulationMeta VALUES(1,{total},0);
                CREATE TABLE Results(
                    Number INTEGER PRIMARY KEY CHECK(Number BETWEEN 1 AND {total}),
                    Category INTEGER NOT NULL CHECK(Category BETWEEN 1 AND 8),
                    Retries INTEGER NOT NULL CHECK(Retries BETWEEN 0 AND 3),
                    Milliseconds INTEGER NOT NULL CHECK(Milliseconds >= 0),
                    TimeoutCount INTEGER NOT NULL CHECK(TimeoutCount BETWEEN 0 AND 4),
                    Unavailable503Count INTEGER NOT NULL CHECK(Unavailable503Count BETWEEN 0 AND 4),
                    Final503 INTEGER NOT NULL CHECK(Final503 IN (0,1)),
                    IngressFaultCount INTEGER NOT NULL CHECK(IngressFaultCount BETWEEN 0 AND 4),
                    FinalIngressFault INTEGER NOT NULL CHECK(FinalIngressFault IN (0,1)),
                    DeviceLabel INTEGER NOT NULL CHECK(DeviceLabel BETWEEN 0 AND {total}),
                    DeviceUseCount INTEGER NOT NULL CHECK(DeviceUseCount BETWEEN 0 AND 1000),
                    CHECK(Final503=0 OR (Category=8 AND Unavailable503Count>0 AND FinalIngressFault=0)),
                    CHECK(FinalIngressFault=0 OR (Category=8 AND IngressFaultCount>0)),
                    CHECK((DeviceLabel=0 AND DeviceUseCount=0 AND TimeoutCount+Unavailable503Count+IngressFaultCount=0)
                        OR (DeviceLabel>0 AND DeviceUseCount>0 AND (Category<>7 OR TimeoutCount>0)
                            AND TimeoutCount+Unavailable503Count+IngressFaultCount
                                = Retries + (Category=7 OR Final503=1 OR FinalIngressFault=1))));
                COMMIT;
                """));
            insert = Prepare(db, """
                INSERT INTO Results(Number,Category,Retries,Milliseconds,TimeoutCount,Unavailable503Count,Final503,
                    IngressFaultCount,FinalIngressFault,DeviceLabel,DeviceUseCount)
                    VALUES(?,?,?,?,?,?,?,?,?,?,?)
                """);
        }
        catch
        {
            setup.Fail();
            // Closing the exclusively owned connection also rolls back incomplete schema creation.
            if (db != 0) Native.sqlite3_close_v2(db);
            db = 0;
            throw;
        }
    }

    internal void Append(StoredOutcome[] buffer, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if ((uint)count > (uint)buffer.Length) throw new ArgumentOutOfRangeException(nameof(count));
        using var batch = DebugTrace.Measure("sqlite.batch", count);
        using (Acquire())
        {
            EnsureWritable();
            if (count == 0) return;
            if (count > total - committed) throw new InvalidDataException("模拟结果超过设定总量。");
            TimedExec(db, "BEGIN IMMEDIATE", "sqlite.begin", count);
            try
            {
                InsertRows(buffer, count);
                TimedExec(db, "COMMIT", "sqlite.commit", count);
                Interlocked.Add(ref committed, count);
            }
            catch
            {
                batch.Fail();
                // Some errors cause an automatic rollback. A failed manual rollback invalidates the writer.
                if (Native.sqlite3_get_autocommit(db) == 0)
                {
                    try { TimedExec(db, "ROLLBACK", "sqlite.rollback", count); }
                    catch { poisoned = true; throw; }
                }
                throw;
            }
        }
    }

    // Monitor lock waits separately from SQLite's own BEGIN/COMMIT waits.
    private Lock.Scope Acquire()
    {
        using var wait = DebugTrace.Measure("sqlite.owner.wait");
        return owner.EnterScope();
    }

    private void InsertRows(StoredOutcome[] buffer, int count)
    {
        using var insertBatch = DebugTrace.Measure("sqlite.insert", count);
        try
        {
            for (int i = 0; i < count; i++)
            {
                ref readonly var value = ref buffer[i];
                Check(Native.sqlite3_bind_int(insert, 1, value.Number));
                Check(Native.sqlite3_bind_int(insert, 2, value.Category));
                Check(Native.sqlite3_bind_int(insert, 3, value.Retries));
                Check(Native.sqlite3_bind_int(insert, 4, value.Milliseconds));
                Check(Native.sqlite3_bind_int(insert, 5, value.TimeoutCount));
                Check(Native.sqlite3_bind_int(insert, 6, value.Unavailable503Count));
                Check(Native.sqlite3_bind_int(insert, 7, value.Final503 ? 1 : 0));
                Check(Native.sqlite3_bind_int(insert, 8, value.IngressFaultCount));
                Check(Native.sqlite3_bind_int(insert, 9, value.FinalIngressFault ? 1 : 0));
                Check(Native.sqlite3_bind_int(insert, 10, value.DeviceLabel));
                Check(Native.sqlite3_bind_int(insert, 11, value.DeviceUseCount));
                int rc = Native.sqlite3_step(insert);
                int reset = Native.sqlite3_reset(insert);
                Expect(rc, Done);
                Check(reset);
            }
        }
        catch { insertBatch.Fail(); throw; }
    }

    internal void Finish(bool completed)
    {
        using var finish = DebugTrace.Measure("sqlite.finish");
        using (Acquire())
        {
            EnsureWritable();
            if (completed && committed != total) throw new InvalidOperationException("仍有模拟结果未提交。");
            Exec(db, completed ? "UPDATE SimulationMeta SET State=1 WHERE Id=1" :
                                 "UPDATE SimulationMeta SET State=2 WHERE Id=1");
            finished = true;
        }
    }

    private void EnsureWritable()
    {
        ObjectDisposedException.ThrowIf(db == 0, this);
        if (finished || poisoned) throw new InvalidOperationException("模拟数据库不可继续写入。");
    }

    // A read-only snapshot of one explicitly selected terminal run. The INTEGER PRIMARY KEY
    // supplies input order directly. A single scan also keeps cancellation responsive when
    // the requested category has no matches (there is no category index).
    internal static int VisitExportRows(string path, int? labelCount, int category, Action<int, int> visit,
        CancellationToken token, IProgress<int>? scanned = null)
    {
        ArgumentNullException.ThrowIfNull(visit);
        if ((uint)category > 8) throw new ArgumentOutOfRangeException(nameof(category));
        token.ThrowIfCancellationRequested();
        using var timing = DebugTrace.Measure("export.scan");
        nint reader = Open(Path.GetFullPath(path), ReadOnly);
        try
        {
            Exec(reader, "BEGIN");
            int total, state;
            var meta = Prepare(reader, "SELECT Total,State FROM SimulationMeta WHERE Id=1");
            try
            {
                Expect(Native.sqlite3_step(meta), Row);
                total = checked((int)Native.sqlite3_column_int64(meta, 0));
                state = checked((int)Native.sqlite3_column_int64(meta, 1));
                Expect(Native.sqlite3_step(meta), Done);
            }
            finally { Check(Native.sqlite3_finalize(meta)); }
            if (state == 0) throw new InvalidOperationException("请在当前模拟任务完成或终止后导出。");
            if (state is not (1 or 2) || total is < 1 or > SyntheticLabels.Limit ||
                (labelCount.HasValue && labelCount.Value != total))
                throw new InvalidDataException("当前任务与导出索引不匹配。");

            int seen = 0, selected = 0, last = 0;
            var query = Prepare(reader, "SELECT Number,Category FROM Results ORDER BY Number");
            try
            {
                int rc;
                while ((rc = Native.sqlite3_step(query)) == Row)
                {
                    int number = checked((int)Native.sqlite3_column_int64(query, 0));
                    int group = checked((int)Native.sqlite3_column_int64(query, 1));
                    if (group is < 1 or > 8 || number <= last || number > total)
                        throw new InvalidDataException("模拟结果编号或分类无效。");
                    last = number;
                    if (category == 0 || group == category)
                    {
                        visit(number, group);
                        selected++;
                    }
                    if ((++seen & 4095) == 0)
                    {
                        scanned?.Report(seen);
                        token.ThrowIfCancellationRequested();
                    }
                }
                Expect(rc, Done);
            }
            finally { Check(Native.sqlite3_finalize(query)); }
            if (state == 1 && seen != total) throw new InvalidDataException("已完成任务的记录数量不一致。");
            token.ThrowIfCancellationRequested();
            Exec(reader, "COMMIT");
            return selected;
        }
        catch (OperationCanceledException) { throw; }
        catch { timing.Fail(); throw; }
        finally { Check(Native.sqlite3_close_v2(reader)); } // Also ends any unfinished read transaction.
    }

    // Self-test only. No schema discovery, migration, recovery or automatic history scanning.
    internal static (long Count, long DistinctNumbers, int State) Inspect(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        nint reader = Open(Path.GetFullPath(path), ReadOnly);
        try
        {
            nint query = Prepare(reader, "SELECT State, Total, (SELECT count(*) FROM Results), (SELECT count(DISTINCT Number) FROM Results) FROM SimulationMeta WHERE Id=1");
            try
            {
                Expect(Native.sqlite3_step(query), Row);
                long state = Native.sqlite3_column_int64(query, 0);
                long size = Native.sqlite3_column_int64(query, 1);
                long count = Native.sqlite3_column_int64(query, 2);
                long distinct = Native.sqlite3_column_int64(query, 3);
                Expect(Native.sqlite3_step(query), Done);
                if (state is < 0 or > 2 || size is < 1 or > 10_000_000 || count > size ||
                    (state == 1 && count != size)) throw new InvalidDataException("模拟数据库统计不一致。");
                // INTEGER PRIMARY KEY aliases rowid, enforcing a unique non-null Number for every row.
                return (count, distinct, (int)state);
            }
            finally { Check(Native.sqlite3_finalize(query)); }
        }
        finally { Check(Native.sqlite3_close_v2(reader)); }
    }

    // Offline acceptance check. No startup or UI status polling ever runs this query.
    internal static long[] InspectCategories(string path)
    {
        nint reader = Open(Path.GetFullPath(path), ReadOnly);
        try
        {
            nint query = Prepare(reader, "SELECT Category,count(*) FROM Results GROUP BY Category");
            try
            {
                long[] counts = new long[8];
                int rc;
                while ((rc = Native.sqlite3_step(query)) == Row)
                {
                    int category = checked((int)Native.sqlite3_column_int64(query, 0));
                    if (category < 1 || category > 8) throw new InvalidDataException();
                    counts[category - 1] = Native.sqlite3_column_int64(query, 1);
                }
                Expect(rc, Done);
                return counts;
            }
            finally { Check(Native.sqlite3_finalize(query)); }
        }
        finally { Check(Native.sqlite3_close_v2(reader)); }
    }

    // Acceptance queries on an explicitly selected new-format database only.
    // These never participate in an application startup, progress update or export.
    internal static StoredDetailTotals InspectDetails(string path)
    {
        nint reader = Open(Path.GetFullPath(path), ReadOnly);
        try
        {
            nint query = Prepare(reader, """
                SELECT COUNT(*),SUM(Retries),SUM(TimeoutCount),SUM(Category=7),SUM(Unavailable503Count),
                    SUM(Final503),SUM(IngressFaultCount),SUM(FinalIngressFault),SUM(DeviceLabel>0),MAX(DeviceUseCount)
                FROM Results
                """);
            try
            {
                Expect(Native.sqlite3_step(query), Row);
                // sqlite3_column_int64 returns 0 for NULL (empty SUM and MAX).
                long V(int col) => Native.sqlite3_column_int64(query, col);
                var sums = new StoredDetailTotals(V(0),V(1),V(2),V(3),V(4),V(5),V(6),V(7),V(8),V(9));
                Expect(Native.sqlite3_step(query), Done);
                return sums;
            }
            finally { Check(Native.sqlite3_finalize(query)); }
        }
        finally { Check(Native.sqlite3_close_v2(reader)); }
    }

    internal static StoredOutcome InspectRow(string path, int number)
    {
        nint reader = Open(Path.GetFullPath(path), ReadOnly);
        try
        {
            nint query = Prepare(reader, """
                SELECT Number,Category,Retries,Milliseconds,TimeoutCount,Unavailable503Count,Final503,
                    IngressFaultCount,FinalIngressFault,DeviceLabel,DeviceUseCount FROM Results WHERE Number=?
                """);
            try
            {
                Check(Native.sqlite3_bind_int(query, 1, number));
                Expect(Native.sqlite3_step(query), Row);
                int V(int col) => checked((int)Native.sqlite3_column_int64(query, col));
                var row = new StoredOutcome(V(0),V(1),V(2),V(3)) { TimeoutCount=V(4),
                    Unavailable503Count=V(5), Final503=V(6)!=0, IngressFaultCount=V(7),
                    FinalIngressFault=V(8)!=0, DeviceLabel=V(9), DeviceUseCount=V(10) };
                Expect(Native.sqlite3_step(query), Done);
                return row;
            }
            finally { Check(Native.sqlite3_finalize(query)); }
        }
        finally { Check(Native.sqlite3_close_v2(reader)); }
    }

    public void Dispose()
    {
        using var close = DebugTrace.Measure("sqlite.close");
        using (Acquire())
        {
            if (db == 0) return;
            int finalized = insert == 0 ? 0 : Native.sqlite3_finalize(insert);
            insert = 0;
            int closed = Native.sqlite3_close_v2(db);
            db = 0;
            Check(finalized);
            Check(closed);
        }
    }

    private static nint Open(string path, int flags)
    {
        using var open = DebugTrace.Measure("sqlite.open");
        int rc = Native.sqlite3_open_v2(path, out nint handle, flags, 0);
        try
        {
            Check(rc);
            Check(Native.sqlite3_busy_timeout(handle, 1500));
            return handle;
        }
        catch
        {
            open.Fail();
            if (handle != 0) Native.sqlite3_close_v2(handle);
            throw;
        }
    }

    private static bool TryEnableWal(nint handle)
    {
        try
        {
            if (ReadJournalMode(handle, "PRAGMA journal_mode=WAL") == "wal") return true;
        }
        catch (IOException) { /* Try the original journal policy on this volume. */ }
        if (ReadJournalMode(handle, "PRAGMA journal_mode=DELETE") != "delete")
            throw new IOException("此数据目录不支持任务日志模式，请选择可写的本地目录。");
        return false;
    }

    private static string? ReadJournalMode(nint handle, string pragma)
    {
        nint query = Prepare(handle, pragma);
        try
        {
            Expect(Native.sqlite3_step(query), Row);
            string? mode = Marshal.PtrToStringUTF8(Native.sqlite3_column_text(query, 0));
            Expect(Native.sqlite3_step(query), Done);
            return mode;
        }
        finally { Check(Native.sqlite3_finalize(query)); }
    }

    private static void Exec(nint handle, string sql) => Check(Native.sqlite3_exec(handle, sql, 0, 0, 0));

    private static void TimedExec(nint handle, string sql, string stage, int count)
    {
        using var span = DebugTrace.Measure(stage, count);
        try { Exec(handle, sql); }
        catch { span.Fail(); throw; }
    }

    private static nint Prepare(nint handle, string sql)
    {
        Check(Native.sqlite3_prepare_v2(handle, sql, -1, out nint statement, 0));
        return statement;
    }

    private static void Check(int code) => Expect(code, 0);

    private static void Expect(int code, int expected)
    {
        if (code == expected) return;
        // SQLITE_BUSY or SQLITE_LOCKED (including their extended return codes).
        if ((code & 255) is 5 or 6) DebugTrace.Mark("sqlite.busy");
        throw new IOException($"模拟数据库操作失败（SQLite {code}）。");
    }

    private static class Native
    {
        private const string Dll = "winsqlite3.dll";

        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string file, out nint db, int flags, nint vfs);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern int sqlite3_close_v2(nint db);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern int sqlite3_busy_timeout(nint db, int ms);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern int sqlite3_exec(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, nint callback, nint state, nint error);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern int sqlite3_prepare_v2(nint db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out nint statement, nint tail);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern int sqlite3_bind_int(nint statement, int index, int value);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern int sqlite3_step(nint statement);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern int sqlite3_reset(nint statement);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern int sqlite3_finalize(nint statement);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern int sqlite3_get_autocommit(nint db);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern long sqlite3_column_int64(nint statement, int index);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern nint sqlite3_column_text(nint statement, int index);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport(Dll, ExactSpelling = true)]
        internal static extern void sqlite3_interrupt(nint db);
    }
}
