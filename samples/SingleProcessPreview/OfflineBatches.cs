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
    internal int MaxOutstanding => 2 * capacity;

    // Called by just one orchestration loop. Model counts can be read safely by
    // that loop after this call. Only the writer's atomic Committed can change.
    internal async Task AdvanceAsync(long until)
    {
        if (writing.IsFaulted) await writing.ConfigureAwait(false);
        int count = await Task.Run(() => model.AdvanceBatch(until, 100_000, first)).ConfigureAwait(false);
        if (count == 0) return;
        // If disk is slow this await applies backpressure; no new rows or tasks accumulate.
        await writing.ConfigureAwait(false);
        var ready = first;
        first = second;
        second = ready;
        writing = Task.Run(() => store.Append(ready, count));
    }

    internal Task DrainAsync() => writing;
}
