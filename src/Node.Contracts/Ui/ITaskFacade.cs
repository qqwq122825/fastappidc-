namespace Node.Contracts.Ui;

/// <summary>Owner-scoped control and read access for local, synthetic tasks.</summary>
/// <remarks>
/// An owner is assigned by the trusted host, never taken from a browser parameter.
/// A missing ID and a foreign ID must be indistinguishable. No method requires a window
/// handle or dispatches task execution to a UI synchronization context.
/// </remarks>
public interface ITaskFacade
{
    // Allocate the handle before any file I/O. prepareOnly registers/prepares the source;
    // otherwise run with default options. Only a trusted local picker or upload store may supply path.
    TaskHandle StartLocal(Guid owner, string path, bool prepareOnly);

    // Accept an owner-bound prepared or preparing source. Return the run handle immediately;
    // pending preparation, failure and cancellation become visible through Snapshot.
    TaskHandle StartSimulation(Guid owner, Guid sourceId, SimulationOptions options);

    // Set the requested gate state idempotently. Paused owners may still have work in flight.
    Snapshot Pause(Guid owner, Guid id, bool paused);

    // Close admissions, hand off unresolved claimed rows as stopped, and drain accepted writes.
    // Returning a Draining snapshot does not imply that the final transaction has completed.
    Snapshot Cancel(Guid owner, Guid id);

    // Zero-based page; size 1..100. Pages use ascending input line within the committed prefix;
    // Within one call, read both the filtered total and rows from the same committed prefix.
    // A subsequent page request may see newer commits. Never block the caller on disk I/O;
    // if the provider only supports synchronous SQLite reads, schedule them off the UI thread.
    // Honor cancellation during the read and release cursors/read transactions promptly.
    Task<PagedRows> PageAsync(Guid owner, Guid id, ResultCategory category, int page, int size,
        CancellationToken ct = default);

    // Return logical rows written, report rows, respect cancellation and leave the caller's stream
    // open on all paths. All exports ZIP, each individual outcome exports UTF-8 TXT.
    Task<long> ExportAsync(Guid owner, Guid id, ResultCategory category, Stream stream,
        CancellationToken ct, IProgress<long>? progress = null);

    // One immutable, internally consistent in-memory read. No disk scan or UI dispatcher.
    Snapshot Snapshot(Guid owner, Guid id);
}
