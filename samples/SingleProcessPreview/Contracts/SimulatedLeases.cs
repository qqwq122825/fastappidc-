namespace SingleProcessPreview.Contracts;

// All timestamps are milliseconds on the same monotonic simulation clock. Labels
// identify local counters only. None of these contracts transports external data.
internal enum LeaseExitKind { Retire, Discard, Invalidate }
internal readonly record struct LeaseExitCounts(long Retired, long Discarded, long Invalidated);

// Each exit increments exactly one counter, once per lease. Normal exhaustion
// retires a lease, unsuccessful preparation discards it, and explicit loss of
// validity invalidates it. Temporary cooldown is not an exit.
internal interface IDeviceLease
{
    int Label { get; }
    int Used { get; }
    int Limit { get; }
    long CooldownUntilMs { get; }
    LeaseExitKind? ExitKind { get; }

    // One owner holds this lease across successive rows. Check eligibility
    // before claiming. CanUse is false before CooldownUntilMs, when Used reaches
    // Limit, while a use is open, and permanently once ExitKind has been set.
    // This query consumes no use and never claims a row.
    bool CanUse(long nowMs);
    // Begins accounting for a row already claimed by its owner. Retries of
    // that row retain its use. There is at most one open use on this device.
    void BeginUse(RowClaim claim);
    // Called after the sink takes ownership in memory. The receipt must match this run and row.
    // The worker does not wait for a SQLite transaction before using or releasing its resources.
    // A business conclusion consumes one use. A stop placeholder closes the
    // open use without charging it. Reaching Limit retires the device.
    void CompleteUse(RowDelivery delivery, HandoffReceipt receipt);
    // Blocks new assignments immediately. Marking the exit and publishing its
    // single count does not clean up an open use. Keep it until the in-memory handoff
    // succeeds. Repeated calls cannot change the first exit or increment totals.
    void Invalidate();
}

internal enum SimulatedPreparation { Pending, Ready, Discarded }

internal interface IDeviceRegistrar
{
    LeaseExitCounts ExitCounts { get; }
    // A pending lease stays with its worker. No row is claimed while preparing.
    IDeviceLease? TryRent(int workerId, long nowMs);
    // Advances only local simulated preparation. Discarded is terminal for the
    // lease. The worker returns to preparation without consuming a row.
    SimulatedPreparation Prepare(IDeviceLease lease, long nowMs);
}

internal interface IHeaderBudget
{
    int DeviceLabel { get; }
    int Used { get; }
    int Limit { get; }
    // Ready requires unused capacity. Exhaustion starts a new local budget
    // for the same device. A pending refresh must not release the device.
    bool Prepare(long nowMs);
    // A simulated attempt consumes one use, including retry attempts.
    void BeginAttempt();
}

internal interface IProxyLease
{
    int Label { get; }
    long IssuedAtMs { get; }
    long RefillAtMs { get; }
    long ExpiresAtMs { get; }
    // IssuedAtMs <= RefillAtMs <= ExpiresAtMs are fixed for this lease.
    // From RefillAtMs onward reject fresh assignments. Existing holders must
    // still check hard expiry before each simulated use, including a retry.
    // At ExpiresAtMs the label is permanently unusable, including for its holder.
    bool CanAssign(long nowMs);
    bool CanUse(long nowMs);
}
