using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SingleProcessPreview;

// Uses only private synthetic fixtures. Results contain numeric acceptance measurements.
internal static class DebugTraceTests
{
    private const string Held = "test.held";
    private const string Fault = "test.error";
    private const string Marker = "test.recovered";

    internal static int Run(out string summary)
    {
        summary = "";
        DirectoryInfo? root = null;
        int step = 500;
        try
        {
            if (DebugTrace.Enabled) return step;
            root = Directory.CreateTempSubdirectory("TraceCanary-");
            string directory = Path.Combine(root.FullName, "logs");
            string? previous = DebugTrace.CurrentFile;
            using (var off = DebugTrace.Measure("test.off", 9)) off.Fail();
            DebugTrace.Mark("test.off");
            DebugTrace.UiPulse();
            DebugTrace.Progress(7, 1);
            if (DebugTrace.Enabled || Directory.Exists(directory) || DebugTrace.CurrentFile != previous) return step;

            step = 501;
            string? first = DebugTrace.Start(directory);
            if (first == null || !DebugTrace.Enabled || first != DebugTrace.CurrentFile ||
                !String.Equals(Path.GetDirectoryName(first), directory, StringComparison.OrdinalIgnoreCase)) return step;
            DebugTrace.UiPulse();
            DebugTrace.Progress(19, 8);
            DebugTrace.SetWorkSource(static () => (27, 16));

            // The UI thread does not pulse while the worker waits. The on-disk evidence
            // must exist before the operation is released, even if its end is never recorded.
            using var release = new ManualResetEventSlim();
            var held = DebugTrace.Measure(Held, 11);
            Task worker = Task.Run(() =>
            {
                try { release.Wait(); }
                finally { held.Dispose(); }
            });
            long observedAge = 0, observedId = 0;
            try
            {
                step = 502;
                bool found = WaitFor(() =>
                {
                    foreach (var record in Read(first, live: true).Where(IsSample))
                    {
                        if (!record.GetProperty("ui_stalled").GetBoolean() || Num(record, "ui_age_ms") < 1950 ||
                            !record.GetProperty("worker_attached").GetBoolean() ||
                            Num(record, "ui_returned") != 19 || Num(record, "ui_committed") != 8 ||
                            Num(record, "returned") != 27 || Num(record, "committed") != 16 ||
                            Num(record, "pending") != 11) continue;
                        foreach (var entry in record.GetProperty("active").EnumerateArray())
                        {
                            var age = Num(entry, "age_ms");
                            if (Name(entry) != Held || !entry.GetProperty("stalled").GetBoolean() || age < 1950) continue;
                            observedAge = (long)age;
                            observedId = entry.GetProperty("id").GetInt64();
                            return true;
                        }
                    }
                    return false;
                });
                if (!found || worker.IsCompleted) return step;
            }
            finally
            {
                DebugTrace.SetWorkSource(null);
                release.Set();
                worker.GetAwaiter().GetResult();
            }

            step = 503;
            using (var failure = DebugTrace.Measure(Fault, 5)) failure.Fail();
            DebugTrace.Mark(Marker, 3);
            DebugTrace.Progress(19, 19);
            if (!WaitFor(() =>
            {
                DebugTrace.UiPulse();
                return Read(first, live: true).Any(record => IsSample(record) &&
                    !record.GetProperty("ui_stalled").GetBoolean() && !record.GetProperty("worker_attached").GetBoolean() &&
                    Num(record, "returned") == 19 &&
                    Num(record, "committed") == 19 && Num(record, "pending") == 0 &&
                    !record.GetProperty("active").EnumerateArray().Any(entry => Name(entry) == Held));
            })) return step;
            DebugTrace.Stop();
            if (DebugTrace.Enabled || DebugTrace.HasLoss) return step;

            step = 504;
            var firstRecords = Read(first);
            if (!ValidSession(firstRecords, out var firstSession)) return step;
            var heldEntries = In(firstRecords, "stages").Where(s => Name(s) == Held).ToArray();
            var errors = In(firstRecords, "stages").Where(s => Name(s) == Fault).ToArray();
            if (heldEntries.Sum(s => Num(s, "count")) != 1 || heldEntries.Sum(s => Num(s, "units")) != 11 ||
                heldEntries.All(s => Num(s, "max_ms") + 1 < observedAge) ||
                errors.Sum(s => Num(s, "count")) != 1 || errors.Sum(s => Num(s, "failed")) != 1 ||
                errors.Sum(s => Num(s, "units")) != 5 ||
                !In(firstRecords, "marks").Any(m => Name(m) == Marker && Num(m, "units") == 3) ||
                firstRecords.Any(r => r.GetRawText().Contains("test.off", StringComparison.Ordinal))) return step;

            step = 511;
            var completedDetails = In(firstRecords, "slow").ToArray();
            var measured = completedDetails.Where(s => Name(s) == Held && Num(s, "id") == observedId &&
                !s.GetProperty("failed").GetBoolean() && Num(s, "units") == 11 && Num(s, "start_ms") >= 0 &&
                Num(s, "elapsed_ms") + 1 >= observedAge).ToArray();
            if (measured.Length != 1 || !completedDetails.Any(s => Name(s) == Fault &&
                s.GetProperty("failed").GetBoolean() && Num(s, "units") == 5 && Num(s, "elapsed_ms") >= 0)) return step;
            // Exercise real fixed-format input and Windows SQLite, with the same bounded
            // compute/writer path as the dashboard. Raw values must never enter the trace.
            step = 505;
            string? second = DebugTrace.Start(directory);
            if (second == null || second == first) return step;
            const string secretName = "private-path-canary-93052";
            const string row = "demo87395121----mock49581326";
            string file = Path.Combine(root.FullName, secretName + ".txt");
            File.WriteAllText(file, string.Concat(Enumerable.Repeat(row + "\n", 37)), new UTF8Encoding(false));
            var input = SyntheticReadTest.CheckSample(file, null, CancellationToken.None, false);
            if (input.Rows != 37) return step;
            step = 506;
            var model = new VirtualSimulation(input.Rows, 4, 3000, 1, 21);
            using (var store = new SimulationStore(Path.Combine(root.FullName, "db"), input.Rows))
            {
                var batches = new OfflineBatches(model, store);
                for (int i = 0; i < 100 && !model.Finished; ++i)
                    batches.AdvanceAsync(1_000_000_000_000L).GetAwaiter().GetResult();
                batches.DrainAsync().GetAwaiter().GetResult();
                if (!model.Finished || store.Committed != 37) return step;
                store.Finish(true);
                DebugTrace.Progress(model.Completed, (int)store.Committed);
            }
            DebugTrace.Stop();
            if (DebugTrace.HasLoss || DebugTrace.Enabled) return step;
            step = 507;
            var integration = Read(second);
            if (!ValidSession(integration, out var secondSession) || firstSession == secondSession ||
                !integration.Any(r => Num(r, "committed", 0) == 37 && Num(r, "pending", -1) == 0)) return step;
            var stats = In(integration, "stages").ToArray();
            foreach (string name in new[] { "file.open", "file.parse.pairs", "batch.compute", "sqlite.insert", "sqlite.commit" })
                if (!stats.Any(s => Name(s) == name && Num(s, "count") > 0)) return step;
            if (stats.Where(s => Name(s) == "sqlite.commit").Sum(s => Num(s, "units")) != 37 ||
                stats.Where(s => Name(s) == "sqlite.insert").Sum(s => Num(s, "units")) != 37) return step;
            string document = File.ReadAllText(second);
            if (new[] { secretName, root.Name, "87395121", "49581326", "----", "test.off" }.Any(s =>
                document.Contains(s, StringComparison.OrdinalIgnoreCase))) return step;

            step = 508;
            // Simulate an unavailable output directory without relying on runner ACLs.
            var blocked = Path.Combine(root.FullName, "not-a-directory");
            File.WriteAllText(blocked, "x");
            if (DebugTrace.Start(Path.Combine(blocked, "child")) is not null || DebugTrace.Enabled) return step;
            DebugTrace.Stop();
            step = 509;
            string? afterError = DebugTrace.Start(directory);
            if (afterError is null || afterError == second || !DebugTrace.Enabled) return step;
            DebugTrace.Stop();
            if (!ValidSession(Read(afterError), out _)) return step;
            step = 512;
            int retained = VerifyRetention(root.CreateSubdirectory("retention").FullName);
            if (retained != 4) return step;
            step = 513;
            long rotatedSize = VerifyRotation(root.CreateSubdirectory("rotation").FullName);
            if (rotatedSize <= 0) return step;
            step = 510;
            root.Delete(true);
            root = null;
            summary = FormattableString.Invariant($"debug_trace_ok=1 debug_stall_seen_ms={observedAge} debug_sqlite_rows=37 debug_sessions_verified=3 debug_slow_linked=1 debug_worker_ahead_of_ui=1 debug_rotated_files=2 debug_rotated_bytes={rotatedSize} debug_closed_and_live_sessions_kept={retained}");
            return 0;
        }
        catch (Exception) { return step; }
        finally
        {
            DebugTrace.SetWorkSource(null);
            DebugTrace.Stop();
            try { root?.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static int VerifyRetention(string directory)
    {
        // Six old sessions predate the live test session. One has another instance's lease.
        string[] files = Enumerable.Range(0, 6).Select(i =>
            Path.Combine(directory, $"trace-20000101T00000{i}000Z-{Guid.NewGuid():N}.jsonl")).ToArray();
        const string contents = "preexisting fixture";
        foreach (var file in files)
        {
            File.WriteAllText(file, contents);
            File.WriteAllText(file + ".1", contents);
        }
        string unrelated = Path.Combine(directory, "trace-user-notes.jsonl");
        File.WriteAllText(unrelated, contents);
        using (var locked = new FileStream(files[0] + ".lock", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            if (DebugTrace.Start(directory) is null) return -1;
            DebugTrace.Stop();
            if (DebugTrace.HasLoss || !File.Exists(files[0]) || !File.Exists(files[0] + ".1") ||
                File.Exists(files[1]) || File.Exists(files[1] + ".1") ||
                File.Exists(files[2]) || File.Exists(files[2] + ".1") ||
                !files.Skip(3).All(f => File.Exists(f) && File.Exists(f + ".1"))) return -1;
        }
        // Its owner has gone away. On the next startup the limit also applies to the old leased session.
        if (DebugTrace.Start(directory) is null) return -1;
        DebugTrace.Stop();
        if (DebugTrace.HasLoss || File.Exists(files[0]) || File.Exists(files[0] + ".1") ||
            File.ReadAllText(unrelated) != contents) return -1;
        return Directory.GetFiles(directory, "trace-*.jsonl").Count(f => f != unrelated);
    }

    private static long VerifyRotation(string directory)
    {
        // The test-only limit uses the production writer; production always uses 4 MiB.
        const int limit = 4096;
        var path = DebugTrace.StartForTest(directory, limit);
        if (path is null || Num(Read(path)[0], "byte_limit") != limit) return -1;
        // Each group still fits in an individual JSON line. Flush a group before queuing the next.
        for (int group = 1; group <= 3; group++)
        {
            int end = group * 1000 + 44;
            for (int n = group * 1000; n <= end; n++) DebugTrace.Mark("test.rotate", n);
            if (!WaitFor(() => In(Read(path, live: true), "marks").Any(m =>
                Name(m) == "test.rotate" && Num(m, "units") == end))) return -1;
        }
        DebugTrace.Stop();
        if (DebugTrace.HasLoss || !File.Exists(path + ".1") || Directory.GetFiles(directory).Length != 2) return -1;
        long currentBytes = new FileInfo(path).Length, oldBytes = new FileInfo(path + ".1").Length;
        if (currentBytes is <= 0 or > limit || oldBytes is <= 0 or > limit) return -1;
        var latest = Read(path);
        var both = Read(path + ".1").Concat(latest).ToArray();
        if (latest.Length == 0 || latest[^1].GetProperty("type").GetString() != "session_stop" ||
            !In(both, "marks").Any(m => Num(m, "units") == 3044) ||
            In(both, "marks").Any(m => Num(m, "units") == 1044)) return -1;
        return currentBytes + oldBytes;
    }

    private static string? Name(JsonElement obj) => obj.GetProperty("stage").GetString();
    private static double Num(JsonElement obj, string name, double fallback = -1) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;
    private static bool IsSample(JsonElement value) => value.GetProperty("type").GetString() == "sample";

    private static IEnumerable<JsonElement> In(JsonElement[] records, string name) =>
        records.Where(r => r.TryGetProperty(name, out _)).SelectMany(r => r.GetProperty(name).EnumerateArray());

    // tolerate an incomplete final append only while the writer has the file open
    private static JsonElement[] Read(string path, bool live = false)
    {
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) when (live) { return []; } // short rename window during rotation
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();
        if (live)
        {
            int end = text.LastIndexOf('\n');
            if (end < 0) return [];
            text = text[..(end + 1)];
        }
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line =>
            {
                using var record = JsonDocument.Parse(line);
                return record.RootElement.Clone();
            }).ToArray();
    }

    private static bool ValidSession(JsonElement[] records, out string session)
    {
        session = "";
        if (records.Length < 2 || records[0].GetProperty("type").GetString() != "session_start" ||
            records[^1].GetProperty("type").GetString() != "session_stop") return false;
        session = records[0].GetProperty("session").GetString() ?? "";
        if (session.Length == 0) return false;
        foreach (var record in records)
        {
            if (record.GetProperty("session").GetString() != session || Num(record, "elapsed_ms") < 0 ||
                !record.GetProperty("utc").TryGetDateTimeOffset(out _) ||
                !SafeValue(record, "") || Num(record, "lost", 0) != 0) return false;
        }
        return true;
    }

    // Only the log envelope and fixed instrumentation labels are allowed string values.
    // An accidentally serialized exception, source path or row would violate this contract.
    private static bool SafeValue(JsonElement value, string key)
    {
        if (value.ValueKind == JsonValueKind.Object)
            return value.EnumerateObject().All(p => SafeValue(p.Value, p.Name));
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().All(e => SafeValue(e, key));
        if (value.ValueKind != JsonValueKind.String) return true;
        if (key is "type" or "utc" or "session") return true;
        return key == "stage" && value.GetString() is { Length: > 0 and <= 96 } label &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    }

    private static bool WaitFor(Func<bool> predicate)
    {
        var watch = Stopwatch.StartNew();
        do
        {
            if (predicate()) return true;
            Thread.Sleep(60);
        }
        while (watch.Elapsed < TimeSpan.FromSeconds(10));
        return false;
    }
}
