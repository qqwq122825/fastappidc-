using System.Collections.Concurrent;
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
    }

    internal static readonly Guid OwnerA = Guid.NewGuid(), OwnerB = Guid.NewGuid();
    internal static readonly RowView Example = new(1, "demo0001", "mock0009", "其他", 3456, 0, 0, 1, new(1, 4), "raw-diagnostic-must-never-reach-ui");
    private readonly ConcurrentDictionary<Guid, Entry> entries = new();
    internal volatile bool GuardWebThread;
    internal int WebCalls;
    internal int DesktopThread { get; set; }
    internal Guid LastSource, LastRun;
    internal int Starts;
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
    public PagedRows Page(Guid owner, Guid id, ResultCategory category, int page, int size)
    {
        var snapshot = Snapshot(owner, id);
        bool any = snapshot.Committed > 0 && category is ResultCategory.All or ResultCategory.Other;
        return new(page, size, any ? 1 : 0, any && page == 0 ? [Example] : []);
    }
    public async Task<long> ExportAsync(Guid owner, Guid id, ResultCategory category, Stream stream,
        CancellationToken ct, IProgress<long>? progress = null)
    {
        var view = Snapshot(owner, id);
        ct.ThrowIfCancellationRequested();
        if (category != ResultCategory.Other || view.Committed == 0) return 0;
        await stream.WriteAsync(Encoding.UTF8.GetBytes("demo0001----mock0009\n"), ct);
        progress?.Report(1);
        return 1;
    }
}
