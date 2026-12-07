# v2026.12.6.16 — ordered-result progress and checkpoint contention

Client release date: 2026-12-07 (Asia/Shanghai). Windows x64; self-contained single file with internal .NET bundle compression.

## Changed orchestration
- `RecoverHead`: keep claim age for diagnostics, but expire only a row with no completed request-stage/retry progress for the configured interval. A worker still making observed retry progress is not expired just because total row age is large.
- `PublishResultAsync`: mark a produced/queued result before channel backpressure; a result already queued is not a missing worker response. Updates never recreate a retired row entry.
- `WriteResults.Drain` and the channel reader: bounded 256-item / 25-ms slices (one individual synchronous write can still exceed the time slice). Recheck watchdog/public progress between slices, including long newly-unblocked contiguous prefixes.
- `Commit`: running metadata/history saves use the existing ordered writer without synchronously waiting in the result consumer. At most one running save remains unacknowledged; public/durable prefix snapshots are still immutable. Save failure is observed and propagated. Final/stop save still awaits the newest snapshot before releasing admission or clearing the live cache.
- Diagnostic fields: `HeadClaimAgeMs`, `HeadInactiveMs`, `HeadResultQueued`, `RowDeadlineKind=NoProgress`; checkpoint `MetadataFile` versus `HistorySqlite` phase, current phase age and separate last/max durations. Ordered `CheckpointSave` timing now measures enqueue for Running, acknowledgement for terminal. The aggregate active phase can also describe a background save while the consumer is idle: `PhaseOwner` and `ConsumerPhase` distinguish the two; use `CheckpointPersistence` for actual background persistence timings. Idle phase age is zero rather than the restored task-start timestamp.

## Unchanged safety and limitations
- No change to account verification, SRP, result classification, per-request timeout budgets, ordinary/deferred retry limits, device ownership/use counts, route rules, success deduplication, or physical output ordering.
- SQLite result append/flush still uses the original single ordered consumer. This release does not alter schema, repair an existing database, remove all storage waits, or eliminate inherent head-of-line waiting while an earlier account is legitimately active.
- A genuinely inactive row or terminal missing result still gets explicit `ROW_NOT_RETURNED` / no business conclusion; late results after that recovery retain the previous policy. This release specifically prevents false expiry of observed active retries and produced-but-queued results; it does not promise every possible late result is substituted.
- Read-ahead cap and memory strategy are unchanged. Device summary remains hidden and runtime snapshots are RAM-only as in v15. Elapsed time and concise speed/remaining line remain; the redundant top-header remaining-time span is hidden, while elapsed and status age stay visible.
- Tests are offline/synthetic, not third-party service acceptance. Cross-published on macOS, not executed on Windows here. A large production-run improvement must be confirmed with a new v16 sample on Windows.

## Upgrade
Normally stop the old task, wait for final save, close its window/process, back up the data directory, then replace only the EXE. Preserve data/settings and do not run two versions against the same workspace. This package does not patch the currently running Windows process or reclassify historical placeholders.
