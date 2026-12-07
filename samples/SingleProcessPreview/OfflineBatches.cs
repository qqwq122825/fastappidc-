namespace SingleProcessPreview;

// Only accepts the fixed, anonymous simulation. Its model owns all virtual slots.
// A single serial writer owns SQLite. There is room for at most two finite batches,
// regardless of the number of synthetic inputs or the difference in their speeds.
internal sealed class OfflineBatches(VirtualSimulation model, SimulationStore store)
{
    private readonly int capacity = Math.Min(16_384, model.Total);
    private StoredOutcome[] first = new StoredOutcome[Math.Min(16_384, model.Total)];
    private StoredOutcome[] second = new StoredOutcome[Math.Min(16_384, model.Total)];
    private Task writing = Task.CompletedTask;
    private int returnedForWatchdog;
    internal int MaxOutstanding => 2 * capacity;

    // The independent watchdog may sample while the UI is stalled. No virtual
    // model state is accessed concurrently: these are atomic batch counters.
    internal (int Returned, int Committed) DebugProgress()
    {
        int committed = (int)store.Committed;
        return (Volatile.Read(ref returnedForWatchdog), committed);
    }

    // Called by just one orchestration loop. Model counts can be read safely by
    // that loop after this call. Only the writer's atomic Committed can change.
    internal async Task AdvanceAsync(long until)
    {
        if (writing.IsFaulted) await writing.ConfigureAwait(false);
        // A queue span ends on the worker, before any calculation or I/O begins.
        var queued = DebugTrace.Measure("batch.compute.queue");
        int count = await Task.Run(() =>
        {
            queued.Dispose();
            using var compute = DebugTrace.Measure("batch.compute");
            try
            {
                int produced = model.AdvanceBatch(until, 100_000, first);
                model.ReturnedSpeed.Add(produced);
                Volatile.Write(ref returnedForWatchdog, model.Completed);
                return produced;
            }
            catch { compute.Fail(); throw; }
        }).ConfigureAwait(false);
        if (count == 0) return;
        // If disk is slow this await applies backpressure; no new rows or tasks accumulate.
        using (var wait = DebugTrace.Measure("batch.backpressure", count))
        {
            try { await writing.ConfigureAwait(false); }
            catch { wait.Fail(); throw; }
        }
        var ready = first;
        first = second;
        second = ready;
        var writeQueue = DebugTrace.Measure("batch.write.queue", count);
        writing = Task.Run(() =>
        {
            writeQueue.Dispose();
            using var write = DebugTrace.Measure("batch.write", count);
            try { store.Append(ready, count); }
            catch { write.Fail(); throw; }
        });
    }

    internal Task DrainAsync() => DebugTrace.Enabled ? TraceDrainAsync(writing) : writing;

    private static async Task TraceDrainAsync(Task writer)
    {
        using var drain = DebugTrace.Measure("batch.drain");
        try { await writer.ConfigureAwait(false); }
        catch { drain.Fail(); throw; }
    }
}
