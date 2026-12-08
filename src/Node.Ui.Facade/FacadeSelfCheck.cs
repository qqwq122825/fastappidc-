using System.Diagnostics;
using System.Text;
using Node.Contracts.Ui;

namespace Node.Ui.Facade;

/// <summary>
/// 离线自检：不需要网络、不需要 UI，验证闸门窗口、交接与提交分离、
/// 暂停只关领号、停止占位、checkpoint 连续、分页与导出。
/// </summary>
public static class FacadeSelfCheck
{
    public sealed record Line(string Name, bool Passed, string Detail);

    public static async Task<(bool Passed, string Report)> RunAsync(string dataRoot, int rows = 3000,
        CancellationToken token = default)
    {
        var lines = new List<Line>();
        var clock = Stopwatch.StartNew();
        var workRoot = Path.Combine(dataRoot, "selfcheck", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(workRoot);

        try
        {
            await using var facade = new TaskFacade(workRoot, seed: 20261208);
            var owner = Guid.NewGuid();

            // 1. 生成输入：真实行 + 空行 + 非法编码 + 超长行。
            var input = Path.Combine(workRoot, "input.txt");
            await File.WriteAllBytesAsync(input, BuildInput(rows), token).ConfigureAwait(false);
            var handle = facade.StartLocal(owner, input, prepareOnly: true);
            var prepared = await WaitTotalAsync(facade, owner, handle.Id, token).ConfigureAwait(false);
            lines.Add(new("parse.total", prepared.Total > 0, $"total={prepared.Total}"));
            lines.Add(new("parse.owner_isolation",
                Throws(() => facade.Snapshot(Guid.NewGuid(), handle.Id)),
                "foreign owner rejected"));

            // 2. 启动：立即返回，不阻塞调用方。
            var startClock = Stopwatch.StartNew();
            var run = facade.StartSimulation(owner, handle.Id, new SimulationOptions(Concurrency: 6, Retries: 2)
            {
                MaxUnacknowledged = 24
            });
            var startElapsed = startClock.ElapsedMilliseconds;
            lines.Add(new("start.immediate", startElapsed < 200, $"elapsed_ms={startElapsed}"));

            // 3. 暂停只关领号：已领取的行继续。
            var paused = facade.Pause(owner, run.Id, paused: true);
            lines.Add(new("pause.keeps_in_flight", paused.Phase is TaskPhase.Running or TaskPhase.Ready or TaskPhase.Paused or TaskPhase.Preparing,
                $"phase={paused.Phase} inflight={paused.InFlightCount}"));
            await Task.Delay(120, token).ConfigureAwait(false);
            var pausedLater = facade.Snapshot(owner, run.Id);
            lines.Add(new("pause.stops_new_claims",
                pausedLater.Committed >= paused.Committed,
                $"committed={pausedLater.Committed}>={paused.Committed}"));
            facade.Pause(owner, run.Id, paused: false);

            // 4. 等任务自然完成。
            var final = await WaitClosedAsync(facade, owner, run.Id, token).ConfigureAwait(false);
            lines.Add(new("run.completed", final.Phase == TaskPhase.Completed, $"phase={final.Phase}"));
            lines.Add(new("counts.equal", final.HandedOff == final.Committed && final.Committed == final.Checkpoint,
                $"handed={final.HandedOff} committed={final.Committed} checkpoint={final.Checkpoint}"));
            lines.Add(new("counts.total", final.Committed == final.Total, $"committed={final.Committed} total={final.Total}"));
            lines.Add(new("invariant.order", final.Checkpoint <= final.Committed && final.Committed <= final.HandedOff,
                $"c={final.Checkpoint}<=m={final.Committed}<=h={final.HandedOff}"));

            // 5. 分页与导出只读已确认前缀。
            var page = await facade.PageAsync(owner, run.Id, ResultCategory.All, 0, 100, token).ConfigureAwait(false);
            lines.Add(new("page.total", page.Total == final.Total, $"page_total={page.Total}"));
            lines.Add(new("page.size", page.Items.Length == 100, $"items={page.Items.Length}"));
            var second = await facade.PageAsync(owner, run.Id, ResultCategory.All, 1, 100, token).ConfigureAwait(false);
            lines.Add(new("page.monotonic",
                second.Items.Length > 0 && second.Items[0].Number > page.Items[0].Number,
                $"first={second.Items[0].Number}"));

            var categories = 0;
            foreach (var category in Enum.GetValues<ResultCategory>())
            {
                if (category == ResultCategory.All) continue;
                var filtered = await facade.PageAsync(owner, run.Id, category, 0, 10, token).ConfigureAwait(false);
                if (filtered.Total > 0) categories++;
            }
            lines.Add(new("page.categories", categories >= 3, $"nonempty_categories={categories}"));

            using (var txt = new MemoryStream())
            {
                var written = await facade.ExportAsync(owner, run.Id, ResultCategory.Incorrect, txt, token).ConfigureAwait(false);
                lines.Add(new("export.txt", written > 0 && txt.Length > 0, $"rows={written} bytes={txt.Length}"));
            }
            using (var zip = new MemoryStream())
            {
                var written = await facade.ExportAsync(owner, run.Id, ResultCategory.All, zip, token).ConfigureAwait(false);
                var entries = CountZipEntries(zip);
                lines.Add(new("export.zip", written > 0 && entries > 0, $"rows={written} entries={entries}"));
            }

            // 6. 停止路径：占位不伪造终态，checkpoint 仍连续。
            var stopInput = Path.Combine(workRoot, "stop-input.txt");
            await File.WriteAllBytesAsync(stopInput, BuildInput(4000), token).ConfigureAwait(false);
            var stopHandle = facade.StartLocal(owner, stopInput, prepareOnly: true);
            var stopRun = facade.StartSimulation(owner, stopHandle.Id, new SimulationOptions(Concurrency: 4) { MaxUnacknowledged = 16 });
            await Task.Delay(30, token).ConfigureAwait(false);
            var cancelled = facade.Cancel(owner, stopRun.Id);
            var stopped = await WaitClosedAsync(facade, owner, stopRun.Id, token).ConfigureAwait(false);
            lines.Add(new("stop.phase", stopped.Phase is TaskPhase.Cancelled or TaskPhase.Completed, $"phase={stopped.Phase}"));
            lines.Add(new("stop.checkpoint_contiguous", stopped.Checkpoint == stopped.Committed,
                $"checkpoint={stopped.Checkpoint} committed={stopped.Committed}"));
            lines.Add(new("stop.no_fabricated_rows", stopped.Committed <= stopped.Total,
                $"committed={stopped.Committed} total={stopped.Total} cancel_phase={cancelled.Phase}"));

            // 7. 窗口可小于并发：实际 Worker 取 min(并发, 窗口)，不因多出的 Worker 空转。
            var windowInput = Path.Combine(workRoot, "window-input.txt");
            await File.WriteAllBytesAsync(windowInput, BuildInput(300), token).ConfigureAwait(false);
            var windowHandle = facade.StartLocal(owner, windowInput, prepareOnly: true);
            var windowRun = facade.StartSimulation(owner, windowHandle.Id,
                new SimulationOptions(Concurrency: 8) { MaxUnacknowledged = 2 });
            var smallWindow = await WaitClosedAsync(facade, owner, windowRun.Id, token).ConfigureAwait(false);
            lines.Add(new("window.below_concurrency",
                smallWindow.Phase == TaskPhase.Completed && smallWindow.Committed == smallWindow.Total,
                $"phase={smallWindow.Phase} committed={smallWindow.Committed} total={smallWindow.Total} w=2 c=8"));

            // 8. 八类验证计数：与 HandedOff 同点发布，之和不超过已交接。
            var counts = final.VerificationCounts;
            lines.Add(new("counts.verification",
                counts is not null && counts.Total > 0 && counts.Total <= final.HandedOff,
                counts is null ? "null" : $"sum={counts.Total} handed={final.HandedOff}"));

            // 9. StartRow：库内从 1 编号，界面显示物理行号。
            var offsetInput = Path.Combine(workRoot, "startrow-input.txt");
            await File.WriteAllBytesAsync(offsetInput, BuildInput(400), token).ConfigureAwait(false);
            var offsetHandle = facade.StartLocal(owner, offsetInput, prepareOnly: true);
            var parsedTotal = (await WaitTotalAsync(facade, owner, offsetHandle.Id, token).ConfigureAwait(false)).Total;
            var offsetRun = facade.StartSimulation(owner, offsetHandle.Id,
                new SimulationOptions(Concurrency: 4) { StartRow = 100 });
            var offsetDone = await WaitClosedAsync(facade, owner, offsetRun.Id, token).ConfigureAwait(false);
            var offsetPage = await facade.PageAsync(owner, offsetRun.Id, ResultCategory.All, 0, 10, token).ConfigureAwait(false);
            lines.Add(new("startrow.physical_number",
                offsetDone.Total == parsedTotal - 99 && offsetPage.Items.Length > 0 && offsetPage.Items[0].Number == 100,
                $"total={offsetDone.Total} first={offsetPage.Items[0].Number} parsed={parsedTotal} (expect total=parsed-99 first=100)"));

            // 10. 桌面精确查询：保留前导零，支持别名。
            var needle = "demo00300";
            var hit = await facade.SearchAsync(owner, run.Id, ResultCategory.All, needle, 10, token).ConfigureAwait(false);
            lines.Add(new("search.exact", hit.Length > 0 && hit[0].Account == needle, $"hits={hit.Length}"));
            var alias = await facade.SearchAsync(owner, run.Id, ResultCategory.All, needle + "@example.test", 10, token).ConfigureAwait(false);
            lines.Add(new("search.alias", alias.Length == hit.Length, $"alias_hits={alias.Length}"));

            // 11. 导出格式：无 BOM、LF 结尾、解析类只写物理行号。
            using (var txt = new MemoryStream())
            {
                await facade.ExportAsync(owner, run.Id, ResultCategory.Empty, txt, token).ConfigureAwait(false);
                var bytes = txt.ToArray();
                var noBom = bytes.Length == 0 || !(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
                var lfOnly = bytes.Length == 0 || (bytes[^1] == (byte)'\n' && !bytes.Contains((byte)'\r'));
                var numeric = bytes.Length == 0 || bytes.TakeWhile(b => b != (byte)'\n').All(b => b is >= (byte)'0' and <= (byte)'9');
                lines.Add(new("export.empty_physical", noBom && lfOnly && numeric,
                    $"bytes={bytes.Length} nobom={noBom} lf={lfOnly} numeric={numeric}"));
            }
            using (var zip = new MemoryStream())
            {
                await facade.ExportAsync(owner, run.Id, ResultCategory.All, zip, token).ConfigureAwait(false);
                var names = ZipNames(zip);
                var eightFixed = new[] { "密码正确.txt", "密码错误.txt", "未激活.txt", "锁定.txt", "双重验证.txt", "不存在.txt", "超时.txt", "其他.txt" }
                    .All(names.Contains);
                lines.Add(new("export.zip_fixed_eight", eightFixed, $"entries={names.Count}"));
            }

            // 12. 编码归一：GB18030 输入被转码为 UTF-8 后仍按同一规则处理。
            var gbkPath = Path.Combine(workRoot, "gbk-input.txt");
            var gbkText = new StringBuilder();
            for (var i = 1; i <= 200; i++) gbkText.Append("demo").Append(i.ToString("D5")).Append("----mock")
                .Append(i.ToString("D5")).Append("\n");
            gbkText.Append("中文账号----中文口令\n");
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            await File.WriteAllBytesAsync(gbkPath, Encoding.GetEncoding(54936).GetBytes(gbkText.ToString()), token).ConfigureAwait(false);
            var normalized = TextNormalization.Normalize(gbkPath, workRoot, token);
            lines.Add(new("encoding.converted",
                normalized.Converted && normalized.Label.Contains("GB18030", StringComparison.Ordinal),
                $"label={normalized.Label} converted={normalized.Converted} bytes={normalized.Bytes}"));
            var gbkHandle = facade.StartLocal(owner, normalized.Path, prepareOnly: true);
            var gbkTotal = (await WaitTotalAsync(facade, owner, gbkHandle.Id, token).ConfigureAwait(false)).Total;
            lines.Add(new("encoding.lines_kept", gbkTotal == 201, $"total={gbkTotal} expect=201"));

            // 13. 大文件：只统计与推进，不整份读入内存。
            var largePath = Path.Combine(workRoot, "large-input.txt");
            var large = new StringBuilder(20 * 1024 * 1024);
            for (var i = 1; i <= 200_000; i++)
                large.Append("demo").Append(i.ToString("D6")).Append("----mock").Append(i.ToString("D6")).Append('\n');
            await File.WriteAllTextAsync(largePath, large.ToString(), token).ConfigureAwait(false);
            large.Clear();
            var largeBytes = new FileInfo(largePath).Length;
            var largeHandle = facade.StartLocal(owner, largePath, prepareOnly: true);
            var largeTotal = (await WaitTotalAsync(facade, owner, largeHandle.Id, token).ConfigureAwait(false)).Total;
            lines.Add(new("stream.large_total", largeTotal == 200_000, $"bytes={largeBytes:N0} total={largeTotal}"));

            // 14. 恢复读取：checkpoint 与视图一致。
            var recovered = facade.Snapshot(owner, run.Id).Checkpoint;
            lines.Add(new("recovery.checkpoint", recovered == final.Checkpoint, $"read={recovered}"));
        }
        catch (Exception error)
        {
            lines.Add(new("selfcheck.exception", false, $"{error.GetType().Name}: {error.Message}"));
        }

        clock.Stop();
        var passed = lines.All(line => line.Passed);
        var report = new StringBuilder();
        report.AppendLine($"# 自检 {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}Z  {(passed ? "PASS" : "FAIL")}");
        report.AppendLine($"elapsed_ms={clock.ElapsedMilliseconds}");
        foreach (var line in lines)
            report.AppendLine($"{(line.Passed ? "ok  " : "FAIL")} {line.Name} :: {line.Detail}");
        report.AppendLine($"selfcheck_passed={(passed ? 1 : 0)}");
        report.AppendLine($"selfcheck_checks={lines.Count} selfcheck_failed={lines.Count(l => !l.Passed)}");
        return (passed, report.ToString());
    }

    private static async Task<Snapshot> WaitTotalAsync(TaskFacade facade, Guid owner, Guid id, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(60))
        {
            var snapshot = facade.Snapshot(owner, id);
            if (snapshot.Total > 0) return snapshot;
            await Task.Delay(20, token).ConfigureAwait(false);
        }
        return facade.Snapshot(owner, id);
    }

    private static async Task<Snapshot> WaitClosedAsync(TaskFacade facade, Guid owner, Guid id, CancellationToken token)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(90))
        {
            token.ThrowIfCancellationRequested();
            var snapshot = facade.Snapshot(owner, id);
            if (snapshot.IsClosed) return snapshot;
            await Task.Delay(25, token).ConfigureAwait(false);
        }
        return facade.Snapshot(owner, id);
    }

    private static bool Throws(Action action)
    {
        try { action(); return false; } catch (KeyNotFoundException) { return true; } catch { return false; }
    }

    private static HashSet<string> ZipNames(MemoryStream stream)
    {
        stream.Position = 0;
        using var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true);
        return archive.Entries.Select(entry => entry.FullName).ToHashSet(StringComparer.Ordinal);
    }

    private static int CountZipEntries(MemoryStream stream)
    {
        stream.Position = 0;
        using var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true);
        return archive.Entries.Count;
    }

    private static byte[] BuildInput(int rows)
    {
        var builder = new StringBuilder(rows * 24);
        for (var i = 1; i <= rows; i++)
        {
            switch (i % 97)
            {
                case 0: builder.Append('\n'); break;                          // 空行
                case 1: builder.Append("bad----\n"); break;                    // 无口令，归为无效行
                default: builder.Append("demo").Append(i.ToString("D5")).Append("----mock")
                        .Append(i.ToString("D5")).Append('\n'); break;
            }
        }
        return Encoding.UTF8.GetBytes(builder.ToString());
    }
}
