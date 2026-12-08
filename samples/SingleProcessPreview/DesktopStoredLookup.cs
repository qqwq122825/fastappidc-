using System.Globalization;
using OfflineDesktop;

namespace SingleProcessPreview;

// Explicit desktop searches only. Never called by startup, status polling or the browser.
internal static class DesktopStoredLookup
{
    internal static Task<RowView[]> FindAsync(string database, SyntheticLabels? labels, int total,
        int deviceLimit, int category, string account, CancellationToken ct) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!OfflineFixtureInput.TryAccount(account, out var canonical))
                throw new ArgumentException("请输入完整的合成账号或示例邮箱。", nameof(account));
            if (total is < 1 or > SyntheticLabels.Limit || (labels != null && labels.Count != total) ||
                deviceLimit is < 1 or > 1000 || (uint)category > 8)
                throw new ArgumentOutOfRangeException(nameof(total));

            uint encoded = 1;
            foreach (char digit in canonical.AsSpan(4)) encoded = encoded * 10 + (uint)(digit - '0');
            return SimulationStore.FindAccount(database, labels, total, deviceLimit, category, canonical, encoded, ct);
        }, ct);
}

internal sealed partial class SimulationStore
{
    internal const int DesktopSearchLimit = 100;

    internal static RowView[] FindAccount(string path, SyntheticLabels? labels, int total,
        int deviceLimit, int category, string canonical, uint encoded, CancellationToken ct)
    {
        using var timing = DebugTrace.Measure("desktop.search");
        nint reader = Open(Path.GetFullPath(path), ReadOnly);
        try
        {
            // Dispose the callback before closing its handle; an old search cannot interrupt a new one.
            using var cancellation = ct.Register(() => Native.sqlite3_interrupt(reader));
            ct.ThrowIfCancellationRequested();
            Check(Native.sqlite3_busy_timeout(reader, 250));
            Exec(reader, "BEGIN");
            nint meta = Prepare(reader, "SELECT Total,State,coalesce((SELECT max(Number) FROM Results),0) FROM SimulationMeta WHERE Id=1");
            int last, state;
            try
            {
                Expect(Native.sqlite3_step(meta), Row);
                if (Native.sqlite3_column_int64(meta, 0) != total) throw new InvalidDataException("当前任务与搜索数据不匹配。");
                state = checked((int)Native.sqlite3_column_int64(meta, 1));
                last = checked((int)Native.sqlite3_column_int64(meta, 2));
                if (state is < 0 or > 2 || last < 0 || last > total) throw new InvalidDataException("离线任务元数据无效。");
            }
            finally { Check(Native.sqlite3_finalize(meta)); }
            if (state == 0 && ReadJournalMode(reader, "PRAGMA journal_mode") != "wal")
                throw new NotSupportedException("此数据目录不支持运行中查询，请在当前任务结束后查询。");
            if (last == 0) return [];

            // Generated ordinal inputs have exactly eight digits; resolve these without a scan.
            if (labels == null && (canonical.Length != 12 || encoded <= 100_000_000 ||
                encoded - 100_000_000 > last)) return [];

            const string select = "SELECT Number,Category,Milliseconds,TimeoutCount,Retries,DeviceUseCount,Final503,FinalIngressFault FROM Results WHERE ";
            nint point = 0, block = 0;
            var found = new List<RowView>(DesktopSearchLimit);
            try
            {
                point = Prepare(reader, select + "Number=?1 AND (?2=0 OR Category=?2)");
                Check(Native.sqlite3_bind_int(point, 2, category));
                if (labels == null) Point((int)(encoded - 100_000_000));
                else
                {
                    block = Prepare(reader, select + "Number BETWEEN ?1 AND ?2 AND (?3=0 OR Category=?3) ORDER BY Number DESC");
                    Check(Native.sqlite3_bind_int(block, 3, category));
                    int[] candidates = new int[SyntheticLabels.SearchBlockSize];
                    while (last > 0 && found.Count < DesktopSearchLimit)
                    {
                        ct.ThrowIfCancellationRequested();
                        int first = ((last - 1) / candidates.Length) * candidates.Length + 1;
                        int count = labels.MatchingRows(encoded, first, last, candidates);
                        // Sparse matches need only primary-key point reads. For dense duplicates,
                        // visit the page once in PK order instead of issuing thousands of seeks.
                        if (count > 0 && count * 8 > last - first + 1)
                        {
                            Check(Native.sqlite3_bind_int(block, 1, first));
                            Check(Native.sqlite3_bind_int(block, 2, last));
                            int at = 0, rc;
                            while (found.Count < DesktopSearchLimit && at < count &&
                                (rc = Native.sqlite3_step(block)) != Done)
                            {
                                Expect(rc, Row);
                                int number = checked((int)Native.sqlite3_column_int64(block, 0));
                                while (at < count && candidates[at] > number) at++;
                                if (at < count && candidates[at] == number) { AddMatch(block, number); at++; }
                            }
                            Check(Native.sqlite3_reset(block));
                        }
                        else for (int i = 0; i < count && found.Count < DesktopSearchLimit; i++) Point(candidates[i]);
                        last = first - 1;
                    }
                }
                ct.ThrowIfCancellationRequested();
                return found.ToArray();
            }
            finally
            {
                // sqlite3_finalize may repeat a prior step error. Preserve the initiating exception.
                if (point != 0) Native.sqlite3_finalize(point);
                if (block != 0) Native.sqlite3_finalize(block);
            }

            void Point(int number)
            {
                ct.ThrowIfCancellationRequested();
                Check(Native.sqlite3_bind_int(point, 1, number));
                int rc = Native.sqlite3_step(point);
                if (rc == Row) AddMatch(point, number);
                else Expect(rc, Done);
                Check(Native.sqlite3_reset(point));
            }

            void AddMatch(nint statement, int number)
            {
                int V(int col) => checked((int)Native.sqlite3_column_int64(statement, col));
                int cat = V(1);
                if (cat is < 1 or > 8) throw new InvalidDataException("模拟分类无效。");
                string outcome = ResultCategories.Label((ResultCategory)cat);
                string reason = cat switch
                {
                    1 => "模拟匹配", 2 => "模拟不匹配", 3 => "模拟未激活", 4 => "模拟锁定",
                    5 => "模拟需要双重验证", 6 => "模拟记录不存在", 7 => "模拟超时",
                    _ when V(6) != 0 => "模拟 503 服务不可用",
                    _ when V(7) != 0 => "模拟入口故障（无响应）", _ => "模拟未知结果"
                };
                found.Add(new RowView(number, canonical,
                    labels?.Password(number) ?? "mock" + number.ToString("D8", CultureInfo.InvariantCulture),
                    outcome, V(2), V(3), 0, V(4) + 1, new DeviceUsage(V(5), deviceLimit), reason));
            }
        }
        catch (IOException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        finally { Check(Native.sqlite3_close_v2(reader)); } // also ends the read-only transaction
    }
}
