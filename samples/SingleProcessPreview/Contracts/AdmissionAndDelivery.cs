using System.Collections.Immutable;

namespace SingleProcessPreview.Contracts;

// Per-run, offline identifiers only. Number is a positive input ordinal; WorkerId is its owner.
internal readonly record struct RowClaim(Guid RunId, long Number, int WorkerId);
// A worker-local snapshot, scoped to the current run and generation of local resource labels.
internal enum PreparationStep { AwaitDevice, Provisioning, AwaitHeader, Ready }
internal readonly record struct WorkerReadiness(Guid RunId, int WorkerId, long Generation, PreparationStep Step);
internal enum AdmissionDecision { NotReady, Paused, Stopped, Exhausted, WindowFull, Claimed }

internal abstract record RowDelivery(RowClaim Claim);
internal sealed record ClassifiedRow(RowClaim Claim, byte Category) : RowDelivery(Claim);
// Independent terminal state: 未验证 / 未回传 / 用户停止. It has no outcome category or timeout.
internal sealed record StoppedWithoutResult(RowClaim Claim) : RowDelivery(Claim);
internal sealed record StopBoundary(long LastClaimedNumber, ImmutableArray<StoppedWithoutResult> Placeholders);
internal readonly record struct OrderedAcknowledgement(Guid RunId, long ThroughNumber);
internal sealed record AcceptedRow(long Number, Task<OrderedAcknowledgement> WhenOrdered);

internal interface IAdmissionGate
{
    // Only the exclusive worker owner may present its current readiness. Incomplete preparation
    // or stale generations leave the cursor untouched. Only Ready can claim, at most one active
    // row per worker. No lease changes or new claims may reuse a previous readiness snapshot.
    // Readiness must be rechecked after a pause or wait. A claim consumes the next ordinal.
    // TryClaim, Pause, Resume, Stop and TryConclude share a single linearization boundary.
    // Once LastClaimedNumber - acknowledged prefix reaches the positive window limit, return
    // WindowFull without consuming an ordinal. A slow first row can only fill that bounded window.
    Guid RunId { get; }
    int MaxUnacknowledged { get; }
    AdmissionDecision TryClaim(WorkerReadiness readiness, out RowClaim claim);
    // Only durable contiguous acknowledgements open window space. Replayed or older ones are harmless.
    // A different run or a prefix beyond the last issued ordinal is invalid.
    void Acknowledge(OrderedAcknowledgement acknowledgement);

    // Close/open future admissions only. Existing claims keep running. Stop cannot be resumed.
    void Pause();
    void Resume();

    // Categories 1..8 represent completed synthetic outcomes. A successful call seals the
    // claim exactly once and makes its caller responsible for submitting that frozen result.
    // Once Stop wins, this returns false and creates no competing result.
    bool TryConclude(RowClaim claim, byte category, out ClassifiedRow? result);

    // Freeze a placeholder for every claimed, still-unresolved row. A previously sealed
    // conclusion always survives. Repeated Stop returns the same immutable boundary.
    // No row beyond LastClaimedNumber is invented. The caller submits all placeholders.
    StopBoundary Stop();
}

internal interface IOrderedResultSink
{
    // Submissions may arrive out of order. Receipt signals acceptance; WhenOrdered succeeds only
    // after a durable contiguous prefix includes this row. Identical resubmission is idempotent;
    // a conflicting payload for the same ordinal is an error. Release resources only after WhenOrdered.
    // Reserve room for the next missing ordinal even while later rows are waiting.
    ValueTask<AcceptedRow> SubmitAsync(RowDelivery row);

    // Called after all producers have submitted their terminal rows, including stop placeholders.
    // Enqueue out-of-order submissions before awaiting their acknowledgements; hold no gate or
    // lease lock while waiting. LastClaimedNumber is zero for an empty run. A gap or write failure
    // must fault completion and affected acknowledgements, without stalling or fabricating rows.
    ValueTask CompleteAsync(long lastClaimedNumber);
}
