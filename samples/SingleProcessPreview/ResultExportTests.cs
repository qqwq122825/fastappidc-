using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace SingleProcessPreview;

internal static class ResultExportTests
{
    private sealed class Probe(Action<int> onReport) : IProgress<int>
    {
        public void Report(int rows) => onReport(rows);
    }

    internal static int Run()
    {
        int step = 980;
        DirectoryInfo? dir = null;
        try
        {
            const int size = 4361;
            dir = Directory.CreateTempSubdirectory("离线导出测试-");
            string root = dir.FullName;
            string txt = Path.Combine(root, "input.txt");
            // Repeated, nonmonotonic label values with leading zeroes reveal sorting by
            // text, accidental deduplication and reconstruction from row numbers.
            static string Pair(int row) => "demo" + (row % 193).ToString("D8", CultureInfo.InvariantCulture) +
                "----mock" + (row % 17).ToString("D3", CultureInfo.InvariantCulture);
            static int Group(int row) => row % 17 == 0 ? 7 : 1 + row % 5;
            var input = Enumerable.Range(1, size).ToArray();
            File.WriteAllText(txt, string.Join("\n", input.Select(Pair)), new UTF8Encoding(false));
            var labels = SyntheticReadTest.CheckSample(txt, null, CancellationToken.None, false).Labels;
            if (labels is not { Count: size }) return step;
            File.Delete(txt);
            string pack = Path.Combine(root, "all.zip"), db;
            string single = Path.Combine(root, "single.txt");
            using (var store = new SimulationStore(root, size))
            {
                db = store.FilePath;
                // Reverse completed order on purpose.
                var values = input.Reverse().Select(n => new StoredOutcome(n, Group(n), 0, 3456)).ToArray();
                store.Append(values, values.Length - 1);
                step = 981;
                // Exercise both exporters with a live writer. Neither may publish a
                // partial result, leak a spool or prevent the next write from committing.
                foreach (var (category, target) in new[] { (0, pack), (7, single) })
                {
                    try { ResultExport.Write(db, labels, category, target, CancellationToken.None); return step; }
                    catch (InvalidOperationException) { }
                    if (!Only(root, db)) return step;
                }
                store.Append([values[^1]], 1);
                store.Finish(true);
            }
            step = 982;
            if (ResultExport.Write(db, labels, 0, pack, CancellationToken.None) != size) return step;
            string[] names = ["密码正确.txt","密码错误.txt","未激活.txt","锁定.txt","双重验证.txt","不存在.txt","超时.txt","其他.txt"];
            static byte[] Expected(IEnumerable<int> rows)
                => Encoding.UTF8.GetBytes(string.Concat(rows.Select(n => Pair(n) + "\n")));
            using (var zip = ZipFile.OpenRead(pack))
            {
                if (!zip.Entries.Select(e => e.FullName).SequenceEqual(names)) return step;
                for (int i = 1; i <= 8; ++i)
                {
                    using var src = zip.GetEntry(names[i-1])!.Open();
                    using var actual = new MemoryStream();
                    src.CopyTo(actual);
                    if (!actual.ToArray().SequenceEqual(Expected(input.Where(n => Group(n) == i)))) return step;
                }
            }
            step = 983;
            var group = input.Where(n => Group(n) == 7).ToArray();
            if (group.Length <= 100 || ResultExport.Write(db, labels, 7, single, CancellationToken.None) != group.Length ||
                !File.ReadAllBytes(single).SequenceEqual(Expected(group))) return step;
            var repeat = SyntheticReadTest.CheckSample(single, null, CancellationToken.None, false);
            if (repeat.Rows != group.Length || repeat.Labels?.Account(1) != labels!.Account(group[0])) return step;
            File.Delete(single);
            step = 984;
            if (ResultExport.Write(db, labels, 6, single, CancellationToken.None) != 0 ||
                new FileInfo(single).Length != 0) return step;
            File.Delete(single);
            step = 985;
            foreach (int k in new[] { 0, 7 })
            {
                string to = Path.Combine(root, ResultExport.FileName(k));
                using var stop = new CancellationTokenSource();
                try
                {
                    ResultExport.Write(db, labels, k, to, stop.Token, new Probe(_ => stop.Cancel()));
                    return step;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                if (!Only(root, db, pack)) return step;
            }
            step = 986;
            string race = Path.Combine(root, "race.zip");
            try
            {
                ResultExport.Write(db, labels, 0, race, CancellationToken.None,
                    new Probe(_ => File.WriteAllText(race, "keep")));
                return step;
            }
            catch (IOException) { }
            if (File.ReadAllText(race) != "keep" || !Only(root, db, pack, race)) return step;
            try { ResultExport.Write(db, labels, 0, race, CancellationToken.None); return step; }
            catch (IOException) { }
            File.Delete(race);
            step = 987;
            string broken = Path.Combine(root, "invalid.db");
            File.WriteAllText(broken, "invalid sqlite fixture");
            try { ResultExport.Write(broken, labels, 0, race, CancellationToken.None); return step; }
            catch (IOException) { }
            if (!Only(root, db, pack, broken)) return step;
            File.Delete(broken);
            // A stopped task may have holes, even with rows committed at the end of the list.
            step = 988;
            string partial;
            using (var store = new SimulationStore(root, size))
            {
                partial = store.FilePath;
                store.Append([new(size, 7, 0, 3500), new(2, 7, 1, 4200)], 2);
                store.Finish(false);
            }
            if (ResultExport.Write(partial, labels, 7, single, CancellationToken.None) != 2 ||
                !File.ReadAllBytes(single).SequenceEqual(Expected([2, size]))) return step;
            File.Delete(single);
            step = 989;
            if (ResultExport.Write(partial, null, 7, single, CancellationToken.None) != 2 ||
                File.ReadAllText(single) != "demo00000002----mock00000002\ndemo00004361----mock00004361\n") return step;
            return 0;
        }
        catch (Exception) { return step; }
        finally { try { dir?.Delete(true); } catch (Exception) { } }
    }

    private static bool Only(string root, string database, params string[] wanted)
    {
        // SQLite owns these exact siblings while the writer is active. Closing a
        // read-only WAL connection can leave them in place as well. Do not hide
        // unrelated files, directories, partial ZIPs or category spools.
        var comparer = StringComparer.OrdinalIgnoreCase;
        var expected = new HashSet<string>(wanted, comparer) { database };
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            if (File.Exists(entry) && (expected.Remove(entry) ||
                comparer.Equals(entry, database + "-wal") || comparer.Equals(entry, database + "-shm"))) continue;
            return false;
        }
        return expected.Count == 0;
    }
}
