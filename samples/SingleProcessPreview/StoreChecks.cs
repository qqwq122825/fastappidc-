using System;
using System.IO;
using System.Linq;

namespace SingleProcessPreview;

// All files belong to a fresh temporary directory. Only checkpoint codes leave this test.
internal static class StoreChecks
{
    private static readonly string[] Names =
        ["全部", "密码正确", "密码错误", "未激活", "锁定", "双重验证", "不存在", "超时", "其他"];

    internal static int Run()
    {
        int step = 350;
        DirectoryInfo? root = null;
        try
        {
            root = Directory.CreateTempSubdirectory("离线模拟自测-");
            StoredOutcome[] first = [new(1, 1, 0, 3100), new(2, 7, 3, 5200)];
            string partialPath, fullPath;
            step = 351;
            using (var partial = new SimulationStore(root.FullName, 4))
            {
                partialPath = partial.FilePath;
                partial.Append(first, 2);
                if (partial.Committed != 2) return step;
                step = 352;
                try { partial.Finish(true); return step; }
                catch (InvalidOperationException) { }
                step = 353;
                if (SimulationStore.Inspect(partialPath) != (2L, 2L, 0)) return step;
                partial.Finish(false);
            }
            step = 354;
            if (SimulationStore.Inspect(partialPath) != (2L, 2L, 2)) return step;

            step = 355;
            using (var store = new SimulationStore(root.FullName, 4))
            {
                fullPath = store.FilePath;
                if (fullPath == partialPath || store.Committed != 0) return step;
                store.Append(first, first.Length);
                step = 356;
                // Number 3 is valid. Number 1 conflicts with the prior commit.
                // The failure must also remove number 3 and leave both earlier rows intact.
                StoredOutcome[] second = [new(3, 3, 1, 6710), first[0]];
                try { store.Append(second, 2); return step; }
                catch (IOException) { }
                step = 357;
                if (store.Committed != 2 || SimulationStore.Inspect(fullPath) != (2L, 2L, 0)) return step;
                step = 358;
                second[1] = new StoredOutcome(4, 8, 2, 9150);
                store.Append(second, 2);
                if (store.Committed != 4) return step;
                store.Finish(true);
                step = 359;
                try { store.Append(first, 1); return step; }
                catch (InvalidOperationException) { }
            }
            step = 360;
            if (SimulationStore.Inspect(fullPath) != (4L, 4L, 1) ||
                SimulationStore.Inspect(partialPath) != (2L, 2L, 2)) return step;

            step = 361;
            const int size = 1027;
            var reference = new VirtualSimulation(size, 47, 4100, 2, 71);
            reference.Advance(long.MaxValue, 30_000);
            if (!reference.Finished || reference.FixtureLabels != 16) return step;
            var order = new StoredOutcome[size];
            foreach (int capacity in new[] { 1, 17 })
            {
                step = capacity == 1 ? 362 : 366;
                var model = new VirtualSimulation(size, 47, 4100, 2, 71);
                var buffer = new StoredOutcome[capacity];
                var seen = new bool[size + 1];
                if (model.AdvanceBatch(long.MaxValue, 0, buffer) != 0 ||
                    model.AdvanceBatch(long.MaxValue, 100, []) != 0 || model.NowMs != 0) return step;

                step++;
                int written = 0;
                while (!model.Finished)
                {
                    // A budget larger than the whole run forces the buffer bound to stop each call.
                    int count = model.AdvanceBatch(long.MaxValue, 30_000, buffer);
                    if (count <= 0 || count != Math.Min(capacity, size - written) ||
                        model.Completed != written + count) return step;
                    for (int i = 0; i < count; ++i)
                    {
                        var row = buffer[i];
                        if (row.Number is < 1 or > size || seen[row.Number] || row.Category is < 1 or > 8 ||
                            row.Retries is < 0 or > 2 || row.Milliseconds < 3000) return step;
                        seen[row.Number] = true;
                        if (capacity == 1) order[written] = row;
                        else if (order[written] != row) return step;
                        written++;
                    }
                }
                step++;
                if (written != size || model.AdvanceBatch(long.MaxValue, 100, buffer) != 0 ||
                    model.NowMs != reference.NowMs || model.Retries != reference.Retries ||
                    model.TimeoutEvents != reference.TimeoutEvents || model.GeneratedLabels != reference.GeneratedLabels ||
                    model.RetiredLabels != reference.RetiredLabels) return step;
                step++;
                int[] totals = [reference.Completed, reference.Correct, reference.Incorrect, reference.Inactive,
                    reference.Locked, reference.TwoFactor, reference.Missing, reference.TimedOut, reference.Other];
                for (int filter = 0; filter <= 8; filter++)
                {
                    var matches = order.Where(r => filter == 0 || r.Category == filter).ToArray();
                    var view = model.Recent(filter);
                    if (matches.Length != totals[filter] || view.Length != Math.Min(100, matches.Length) ||
                        !view.SequenceEqual(reference.Recent(filter))) return step;
                    for (int i = 0; i < view.Length; i++)
                    {
                        var stored = matches[matches.Length - 1 - i];
                        var row = view[i];
                        if (row.Number != stored.Number || row.Outcome != Names[stored.Category] ||
                            row.Retries != stored.Retries || row.ElapsedMs != stored.Milliseconds ||
                            string.IsNullOrWhiteSpace(row.Reason) || row.DeviceLabel < 1 ||
                            row.FromFixture != (row.DeviceLabel <= 16) ||
                            row.RouteLabel != (row.DeviceLabel - 1) % 32 + 1) return step;
                    }
                }
            }

            step = 370;
            var timed = new VirtualSimulation(17, 1, 1000, 3, 27, deviceUses: 8);
            var single = new StoredOutcome[1];
            // Inspect each animation frame, including retries before rows 8 and 16 settle.
            for (int i = 0; i < 300 && !timed.Finished; ++i)
            {
                step = 371;
                int before = timed.Completed;
                int n = timed.AdvanceBatch(long.MaxValue, 1, single);
                if (timed.Completed != before + n || timed.TimedOut != timed.Completed ||
                    timed.FixtureLabels != 1 || timed.GeneratedLabels != timed.Completed / 8 ||
                    timed.RetiredLabels != timed.Completed / 8) return step;
                if (n == 0) continue;
                step = 372;
                var last = timed.Recent(7)[0];
                var stored = new StoredOutcome(before + 1, 7, 3, (int)last.ElapsedMs)
                    { TimeoutCount = 4, DeviceLabel = before / 8 + 1, DeviceUseCount = before % 8 + 1 };
                if (single[0] != stored ||
                    last.DeviceLabel != before / 8 + 1 || last.FromFixture != (before < 8) ||
                    last.RouteLabel != last.DeviceLabel || last.Reason != "模拟超时") return step;
            }
            step = 373;
            if (!timed.Finished || timed.TimedOut != 17 || timed.Retries != 51 || timed.TimeoutEvents != 68 ||
                timed.RetiredLabels != 2 || timed.GeneratedLabels != 2) return step;
            step = 374;
            var all = timed.Recent();
            if (all.Length != 17 || !all.SequenceEqual(timed.Recent(0)) || !all.SequenceEqual(timed.Recent(7)))
                return step;
            for (int i = 0; i < all.Length; i++)
                if (all[i].Number != 17 - i || all[i].Outcome != "超时" || all[i].Retries != 3) return step;
            for (int filter = 1; filter <= 8; filter++)
                if (filter != 7 && timed.Recent(filter).Length != 0) return step;

            step = ResultDetailTests.Run(root.FullName);
            if (step != 0) return step;
            step = 379;
            root.Delete(true);
            root = null;
            return 0;
        }
        catch (Exception) { return step; }
        finally
        {
            try { root?.Delete(true); }
            catch (Exception) { /* Keep the original failing checkpoint. */ }
        }
    }
}
