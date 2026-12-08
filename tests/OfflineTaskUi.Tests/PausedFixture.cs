using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using Node.Contracts.Ui;

namespace OfflineTaskUi.Tests;

// A controlled test double. No file parsing, task scheduler or connection to an external service.
internal sealed class PausedFixture : ITaskFacade
{
    private sealed class Entry
    {
        internal required Guid Owner;
        internal required Snapshot View;
        internal bool Source;
        internal bool ImportOnly;
        internal bool Bulk;
    }

    internal static readonly Guid OwnerA = Guid.NewGuid(), OwnerB = Guid.NewGuid();
    internal static readonly RowView Example = new(1, "demo0001", "mock0009", "其他", 3456, 0, 0, 1, new(1, 4), "raw-diagnostic-must-never-reach-ui");
    internal static readonly (ResultCategory Category, RowView Row)[] ImportRows =
    [
        (ResultCategory.Incorrect, new(1, "demo1", "mock1", "密码错误", 3, 0, 0, 1, new(1, 4), "密码错误")),
        (ResultCategory.Parsed, new(2, "demo2", "mock2", "解析成功未验证", 0, 0, 0, 0, new(0, 0), "解析成功未验证")),
        (ResultCategory.Empty, new(3, "", "", "空行", 0, 0, 0, 0, new(0, 0), "空行")),
        (ResultCategory.InvalidUtf8, new(4, "", "", "编码非法", 0, 0, 0, 0, new(0, 0), "编码非法")),
        (ResultCategory.TooLong, new(5, "", "", "超长行", 0, 0, 0, 0, new(0, 0), "超长行")),
        (ResultCategory.Skipped, new(6, "demo6", "mock6", "已成功跳过", 0, 0, 0, 0, new(0, 0), "已成功跳过"))
    ];

    // Old matching rows and a large tail of unrelated records share a single committed task.
    internal const int BulkCount = 2731;
    private static readonly RowView[] BulkRows = Enumerable.Range(1, BulkCount).Select(n =>
        new RowView(n, n switch { 1 => "demo0001", <= 130 => "demo042", 131 or 132 => "demo1", _ => $"demo{n:D4}" },
            $"mock{n:D4}", "其他", 1, 0, 0, 1, new(1, 2), "其他")).ToArray();
    internal int DesktopCalls, PagedCalls;
    internal string? LastDesktopAccount;
    internal Guid OpenBulkFixture(Guid owner)
    {
        var (id, entry) = Create(owner, false);
        lock (entry)
        {
            entry.Bulk = true;
            entry.View = new Snapshot(id, TaskPhase.Completed, BulkCount, BulkCount, BulkCount, BulkCount);
        }
        return id;
    }

    internal sealed class PendingRead(Guid id, ResultCategory category, bool deliverAfterCancellation)
    {
        internal Guid Id => id;
        internal ResultCategory Category => category;
        internal bool DeliverAfterCancellation => deliverAfterCancellation;
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private PendingRead? nextRead;
    internal PendingRead BlockNextPage(Guid id, ResultCategory category, bool deliverAfterCancellation = false)
    {
        var gate = new PendingRead(id, category, deliverAfterCancellation);
        if (Interlocked.CompareExchange(ref nextRead, gate, null) != null) throw new InvalidOperationException("test read already queued");
        return gate;
    }
    internal Guid OpenImportFixture(Guid owner)
    {
        var (id, e) = Create(owner, false);
        int n = ImportRows.Length;
        lock (e)
        {
            e.ImportOnly = true;
            e.View = new Snapshot(id, TaskPhase.Completed, n, n, n, n)
                { DevicePoolCount = 0, EntryPoolCount = 2, InFlightCount = 0, PreparationRetryCount = 5 };
        }
        return id;
    }
    private readonly ConcurrentDictionary<Guid, Entry> entries = new();
    internal volatile bool GuardWebThread;
    internal int WebCalls;
    internal int DesktopThread { get; set; }
    internal Guid LastSource, LastRun;
    internal int Starts;
    internal int? LastWindow;
    internal ResultCategory LastExport;
    internal int WrongThread;
    private void Observe()
    {
        if (!GuardWebThread) return;
        Interlocked.Increment(ref WebCalls);
        if (Environment.CurrentManagedThreadId == DesktopThread) Interlocked.Increment(ref WrongThread);
    }
    private (Guid, Entry) Create(Guid owner, bool source)
    {
        var id = Guid.NewGuid();
        var e = new Entry { Owner = owner, Source = source, View = new(id, TaskPhase.Preparing, 3, 0, 0, 0) };
        if (!entries.TryAdd(id, e)) throw new InvalidOperationException();
        return (id, e);
    }
    private Entry Find(Guid owner, Guid id) =>
        entries.TryGetValue(id, out var e) && e.Owner == owner ? e : throw new KeyNotFoundException();

    public TaskHandle StartLocal(Guid owner, string path, bool prepareOnly)
    {
        Observe();
        if (!prepareOnly) throw new InvalidOperationException("This fixture uses prepare-only sources.");
        var (id, _) = Create(owner, true);
        LastSource = id;
        return new(id);
    }
    public TaskHandle StartSimulation(Guid owner, Guid sourceId, SimulationOptions options)
    {
        Observe();
        if (!Find(owner, sourceId).Source) throw new ArgumentException();
        var (id, _) = Create(owner, false);
        LastRun = id;
        LastWindow = options.MaxUnacknowledged;
        Interlocked.Increment(ref Starts);
        return new(id);
    }
    // The test leaves this gate closed until it has observed the handle and Preparing snapshot.
    internal void ReleasePreparation(Guid owner, Guid id)
    {
        var e = Find(owner, id);
        lock (e) e.View = e.View with { Phase = TaskPhase.Running, HandedOff = 2, Committed = 1, Checkpoint = 1 };
    }
    internal void FinishDrain(Guid owner, Guid id)
    {
        var e = Find(owner, id);
        lock (e) e.View = e.View with { Phase = TaskPhase.Cancelled, Committed = 2, Checkpoint = 2 };
    }
    public Snapshot Snapshot(Guid owner, Guid id)
    {
        Observe();
        var e = Find(owner, id);
        lock (e) return e.View;
    }
    public Snapshot Pause(Guid owner, Guid id, bool paused)
    {
        Observe();
        var e = Find(owner, id);
        lock (e) return e.View = e.View with { Phase = paused ? TaskPhase.Paused : TaskPhase.Running };
    }
    public Snapshot Cancel(Guid owner, Guid id)
    {
        Observe();
        var e = Find(owner, id);
        lock (e) return e.View = e.View with { Phase = TaskPhase.Draining };
    }
    public async Task<PagedRows> PageAsync(Guid owner, Guid id, ResultCategory category, int page, int size,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = Snapshot(owner, id);
        var entry = Find(owner, id);
        Interlocked.Increment(ref PagedCalls);
        await WaitAtReadGate(id, category, ct).ConfigureAwait(false);
        if (entry.Bulk)
        {
            bool included = category is ResultCategory.All or ResultCategory.Other;
            return new(page, size, included ? BulkCount : 0, included
                ? BulkRows.Skip(checked(page * size)).Take(size).ToImmutableArray() : []);
        }
        if (entry.ImportOnly)
        {
            var filtered = ImportRows.Where(x => category == ResultCategory.All || x.Category == category)
                .Select(x => x.Row).ToArray();
            return new(page, size, filtered.Length, (long)page * size >= filtered.Length
                ? [] : filtered.Skip(page * size).Take(size).ToImmutableArray());
        }
        bool any = snapshot.Committed > 0 && category is ResultCategory.All or ResultCategory.Other;
        return new(page, size, any ? 1 : 0, any && page == 0 ? [Example] : []);
    }
    private async Task WaitAtReadGate(Guid id, ResultCategory category, CancellationToken ct)
    {
        var gate = Volatile.Read(ref nextRead);
        if (gate != null && gate.Id == id && gate.Category == category &&
            ReferenceEquals(Interlocked.CompareExchange(ref nextRead, null, gate), gate))
        {
            gate.Started.TrySetResult();
            try
            {
                // Use a deadline only to fail a broken test. The normal path is token cancellation.
                await Task.Delay(Timeout.Infinite, ct).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                gate.Cancelled.TrySetResult();
                if (!gate.DeliverAfterCancellation) throw;
            }
        }
    }
    internal async Task<ImmutableArray<RowView>> ReadDesktopRowsAsync(Guid owner, Guid id, ResultCategory category,
        string? exactAccount, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = Snapshot(owner, id);
        var entry = Find(owner, id);
        Interlocked.Increment(ref DesktopCalls);
        LastDesktopAccount = exactAccount;
        await WaitAtReadGate(id, category, ct).ConfigureAwait(false);
        IEnumerable<RowView> input;
        if (entry.Bulk)
            input = category is ResultCategory.Other or ResultCategory.All ? BulkRows : Array.Empty<RowView>();
        else if (entry.ImportOnly)
            input = ImportRows.Where(r => category == ResultCategory.All || r.Category == category).Select(r => r.Row);
        else
            input = snapshot.Committed > 0 && (category is ResultCategory.All or ResultCategory.Other) ? [Example] : [];
        return input.Where(r => exactAccount == null || string.Equals(r.Account, exactAccount, StringComparison.Ordinal))
            .Reverse().Take(100).ToImmutableArray();
    }
    public async Task<long> ExportAsync(Guid owner, Guid id, ResultCategory category, Stream stream,
        CancellationToken ct, IProgress<long>? progress = null)
    {
        var view = Snapshot(owner, id);
        LastExport = category;
        ct.ThrowIfCancellationRequested();
        if (category != ResultCategory.Other || view.Committed == 0) return 0;
        await stream.WriteAsync(Encoding.UTF8.GetBytes("demo0001----mock0009\n"), ct);
        progress?.Report(1);
        return 1;
    }
}
