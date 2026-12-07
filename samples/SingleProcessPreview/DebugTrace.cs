using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace SingleProcessPreview;

// No filenames, input data, secrets, exception text or request contents are accepted.
// The application passes fixed stage literals and numeric units only.
internal static class DebugTrace
{
    private const int ProductionByteLimit = 4 * 1024 * 1024;
    private static readonly object lifecycle = new();
    private static Session? current, last;
    private static int startFailed;
    private static Func<(int Returned, int Committed)>? workSource;

    // Installed once per dashboard run. Reads only two batch-level counters, with no
    // UI callback or database query. This keeps progress visible if the UI cannot pump.
    internal static void SetWorkSource(Func<(int Returned, int Committed)>? source) =>
        Volatile.Write(ref workSource, source);

    internal static bool Enabled => Volatile.Read(ref current) is { Accepting: true };
    internal static string? CurrentFile => Volatile.Read(ref last)?.FilePath;
    internal static bool HasLoss => Volatile.Read(ref startFailed) != 0 ||
        Volatile.Read(ref last) is { HasLoss: true };

    // Starting a session opens its own local log. The UI may call this off its message loop.
    internal static string? Start(string? directory = null) => StartCore(directory, ProductionByteLimit);

    // Private fixture seam only. No switch or configuration changes the production size limit.
    internal static string? StartForTest(string directory, int byteLimit)
    {
        if (!PreviewLog.Testing || string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) ||
            byteLimit is < 4096 or > ProductionByteLimit) return null;
        return StartCore(directory, byteLimit);
    }

    private static string? StartCore(string? directory, int byteLimit)
    {
        lock (lifecycle)
        {
            if (current is { Accepting: true } existing) return existing.FilePath;
            Session? session = null;
            try
            {
                if (directory == null)
                {
                    var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (string.IsNullOrWhiteSpace(root)) throw new IOException();
                    directory = Path.Combine(root, "SingleProcessPreview", "logs", "debug");
                }
                session = new Session(Path.GetFullPath(directory), byteLimit);
                session.Launch();
                Volatile.Write(ref last, session);
                Volatile.Write(ref current, session);
                Volatile.Write(ref startFailed, 0);
                return session.FilePath;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
            {
                session?.Release();
                Volatile.Write(ref current, null);
                Volatile.Write(ref startFailed, 1);
                return null;
            }
        }
    }

    internal static void Stop()
    {
        Session? ending;
        lock (lifecycle)
        {
            ending = Interlocked.Exchange(ref current, null);
            ending?.RequestStop();
        }
        ending?.WaitForStop();
    }

    internal static TraceScope Measure(string stage, long units = 0) =>
        Volatile.Read(ref current)?.Begin(stage, units) ?? default;

    internal static void Mark(string stage, long units = 0) =>
        Volatile.Read(ref current)?.Mark(stage, units);

    internal static void UiPulse() => Volatile.Read(ref current)?.Pulse();
    internal static void Progress(int returned, int committed) =>
        Volatile.Read(ref current)?.SetProgress(returned, committed);

    internal readonly struct TraceScope : IDisposable
    {
        private readonly Session? session;
        private readonly long id;
        internal TraceScope(Session session, long id) { this.session = session; this.id = id; }
        internal void Fail() => session?.Fail(id);
        public void Dispose() => session?.End(id);
    }

    internal sealed class Session
    {
        private const int IntervalMs = 1000, SlowMs = 250, StallMs = 2000, KeepSessions = 4;
        private static readonly long SlowTicks = (long)Math.Ceiling(SlowMs * (Stopwatch.Frequency / 1000d));
        private const int ActiveLimit = 256, StageLimit = 128, MarkLimit = 256;
        private readonly int byteLimit;
        private readonly object gate = new();
        private readonly Thread worker;
        private readonly string sessionId = Guid.NewGuid().ToString("N");
        private readonly long start = Stopwatch.GetTimestamp();
        private readonly Dictionary<long, Operation> active = new();
        private Dictionary<string, Bucket> stats = new(StringComparer.Ordinal);
        private List<Marker> marks = [];
        private List<Slow> slow = [];
        private FileStream? output, lease;
        private long nextId, pulseAt, progress, dropped;
        private int ending, ioError, timedOut;

        internal string FilePath { get; }
        internal bool Accepting => Volatile.Read(ref ending) == 0;
        internal bool HasLoss => Interlocked.Read(ref dropped) != 0 || Volatile.Read(ref ioError) != 0 ||
            Volatile.Read(ref timedOut) != 0;

        private readonly record struct Operation(string Stage, long Start, long Units, bool Failed);
        private sealed class Bucket
        {
            public long Count, TotalTicks, MaxTicks, Units, Failed;
        }
        private readonly record struct Marker(string stage, double at_ms, long units);
        private readonly record struct Slow(string stage, long id, double start_ms, double elapsed_ms,
            long units, bool failed);

        internal Session(string directory, int limit)
        {
            byteLimit = limit;
            Directory.CreateDirectory(directory);
            string stamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture);
            FilePath = Path.Combine(directory, $"trace-{stamp}-{sessionId}.jsonl");
            worker = new Thread(Collect) { IsBackground = true, Name = "Preview diagnostic sampler" };
            try
            {
                // Hold this lease through rotation. Other simulator instances skip active sessions.
                lease = new FileStream(FilePath + ".lock", FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 1, FileOptions.DeleteOnClose);
                output = OpenNew(FilePath);
                Write(new { type = "session_start", utc = DateTimeOffset.UtcNow, session = sessionId,
                    elapsed_ms = Millis(Stopwatch.GetTimestamp() - start), schema = 1, pid = Environment.ProcessId,
                    interval_ms = IntervalMs, slow_ms = SlowMs, stall_ms = StallMs, byte_limit = byteLimit });
            }
            catch { Release(); throw; }
        }

        internal void Launch() => worker.Start();
        internal void RequestStop()
        {
            lock (gate)
            {
                Volatile.Write(ref ending, 1);
                Monitor.PulseAll(gate);
            }
        }
        internal void WaitForStop()
        {
            if (!worker.Join(1500)) Volatile.Write(ref timedOut, 1);
        }
        internal void Release()
        {
            try { output?.Dispose(); } catch (Exception) { Volatile.Write(ref ioError, 1); }
            try { lease?.Dispose(); } catch (Exception) { Volatile.Write(ref ioError, 1); }
        }

        private static bool Valid(string stage)
        {
            // Non-interned dynamic input is rejected even if it happens to look like an identifier.
            if (stage is not { Length: > 0 and <= 64 } || !ReferenceEquals(string.IsInterned(stage), stage)) return false;
            foreach (char c in stage) if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')) return false;
            return true;
        }
        private static double Millis(long ticks) => Math.Round(ticks * (1000d / Stopwatch.Frequency), 3);

        internal TraceScope Begin(string stage, long units)
        {
            if (!Accepting) return default;
            if (!Valid(stage)) { Interlocked.Increment(ref dropped); return default; }
            lock (gate)
            {
                if (!Accepting) return default;
                if (active.Count == ActiveLimit) { Interlocked.Increment(ref dropped); return default; }
                var id = ++nextId;
                active.Add(id, new Operation(stage, Stopwatch.GetTimestamp(), units, false));
                return new TraceScope(this, id);
            }
        }
        internal void Fail(long id)
        {
            lock (gate) if (Accepting && active.TryGetValue(id, out var op)) active[id] = op with { Failed = true };
        }
        internal void End(long id)
        {
            long end = Stopwatch.GetTimestamp();
            lock (gate)
            {
                if (!Accepting || !active.Remove(id, out var op)) return;
                if (!stats.TryGetValue(op.Stage, out var b))
                {
                    if (stats.Count == StageLimit) { Interlocked.Increment(ref dropped); return; }
                    stats.Add(op.Stage, b = new Bucket());
                }
                long elapsed = Math.Max(0, end - op.Start);
                b.Count++; if (op.Failed) b.Failed++;
                b.Units += op.Units; b.TotalTicks += elapsed; b.MaxTicks = Math.Max(b.MaxTicks, elapsed);
                if (op.Failed || elapsed >= SlowTicks)
                {
                    if (slow.Count < MarkLimit)
                        slow.Add(new Slow(op.Stage, id, Millis(op.Start - start), Millis(elapsed), op.Units, op.Failed));
                    else Interlocked.Increment(ref dropped);
                }
            }
        }
        internal void Mark(string stage, long units)
        {
            if (!Accepting) return;
            if (!Valid(stage)) { Interlocked.Increment(ref dropped); return; }
            lock (gate)
            {
                if (!Accepting) return;
                if (marks.Count == MarkLimit) { Interlocked.Increment(ref dropped); return; }
                marks.Add(new Marker(stage, Millis(Stopwatch.GetTimestamp() - start), units));
            }
        }
        internal void Pulse() => Volatile.Write(ref pulseAt, Stopwatch.GetTimestamp());
        internal void SetProgress(int returned, int committed)
        {
            if (returned < 0 || committed < 0 || committed > returned) { Interlocked.Increment(ref dropped); return; }
            Interlocked.Exchange(ref progress, ((long)returned << 32) | (uint)committed);
        }

        private void Collect()
        {
            try
            {
                Prune();
                while (true)
                {
                    bool stop;
                    lock (gate)
                    {
                        if (Accepting) Monitor.Wait(gate, IntervalMs);
                        stop = !Accepting;
                    }
                    Sample(stop);
                    if (stop) break;
                }
            }
            catch (Exception) { Volatile.Write(ref ioError, 1); }
            finally { Volatile.Write(ref ending, 1); Release(); }
        }

        private void Sample(bool stop)
        {
            Dictionary<string, Bucket> finished;
            List<Marker> noted;
            List<Slow> detail;
            KeyValuePair<long, Operation>[] open;
            long now;
            lock (gate)
            {
                now = Stopwatch.GetTimestamp();
                open = active.ToArray();
                finished = stats; stats = new(StringComparer.Ordinal);
                noted = marks; marks = [];
                detail = slow; slow = [];
            }
            // All formatting, sorting and disk I/O are outside the data lock.
            var running = open.Select(pair =>
            {
                var op = pair.Value; double age = Millis(now - op.Start);
                return new { stage = op.Stage, id = pair.Key, units = op.Units, age_ms = age, stalled = age >= StallMs };
            }).ToArray();
            var aggregates = finished.Select(pair =>
            {
                var b = pair.Value;
                return new { stage = pair.Key, count = b.Count, failed = b.Failed, units = b.Units,
                    total_ms = Millis(b.TotalTicks), max_ms = Millis(b.MaxTicks) };
            }).ToArray();
            long heartbeat = Volatile.Read(ref pulseAt);
            // Before the first UI pulse, an outstanding startup stage is still visible in 'active'.
            double? uiAge = heartbeat == 0 ? null : Millis(Math.Max(0, now - heartbeat));
            long pairCounts = Interlocked.Read(ref progress);
            int uiReturned = (int)(pairCounts >> 32), uiCommitted = (int)(pairCounts & int.MaxValue);
            var source = Volatile.Read(ref workSource);
            var (returned, committed) = source?.Invoke() ?? (uiReturned, uiCommitted);
            Write(new { type = stop ? "session_stop" : "sample", utc = DateTimeOffset.UtcNow, session = sessionId,
                elapsed_ms = Millis(now - start), ui_age_ms = uiAge, ui_stalled = uiAge >= StallMs,
                returned, committed, pending = returned - committed, ui_returned = uiReturned,
                ui_committed = uiCommitted, worker_attached = source != null, lost = Interlocked.Read(ref dropped),
                threadpool_threads = ThreadPool.ThreadCount, threadpool_pending = ThreadPool.PendingWorkItemCount,
                managed_bytes = GC.GetTotalMemory(false), active = running, stages = aggregates, marks = noted, slow = detail });
        }

        private static FileStream OpenNew(string path) => new(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.Read, 16 * 1024, FileOptions.SequentialScan);

        private void Write(object record)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record);
            if (bytes.Length + 1 > byteLimit) { Interlocked.Increment(ref dropped); return; }
            if (output!.Position + bytes.Length + 1 > byteLimit)
            {
                output.Dispose(); output = null;
                File.Move(FilePath, FilePath + ".1", overwrite: true);
                output = OpenNew(FilePath);
            }
            output.Write(bytes);
            output.WriteByte((byte)'\n');
            output.Flush(); // Flush every heartbeat so a force-closed application leaves a useful tail.
        }

        private static bool IsTraceName(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            var parts = name.Split('-');
            return parts.Length == 3 && parts[0] == "trace" &&
                DateTime.TryParseExact(parts[1], "yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _) && Guid.TryParseExact(parts[2], "N", out _);
        }

        private void Prune()
        {
            try
            {
                string root = Path.GetDirectoryName(FilePath)!;
                var files = Directory.EnumerateFiles(root, "trace-*.jsonl", SearchOption.TopDirectoryOnly)
                    .Where(IsTraceName).OrderByDescending(Path.GetFileName, StringComparer.Ordinal).Skip(KeepSessions);
                foreach (var old in files)
                {
                    if (string.Equals(old, FilePath, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        using var guard = new FileStream(old + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                            FileShare.None, 1, FileOptions.DeleteOnClose);
                        File.Delete(old + ".1");
                        File.Delete(old);
                    }
                    catch (IOException) { /* e.g. running session lease, or a reader still using the file */ }
                    catch (UnauthorizedAccessException) { /* do not affect the current diagnostic session */ }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
