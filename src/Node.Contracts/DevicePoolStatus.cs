namespace Node.Contracts;

/// <summary>Host-wide device inventory; optional v15 metadata distinguishes unknown/stale display snapshots.</summary>
public sealed record DevicePoolStatus
{
    // Null keeps older synthetic/status consumers compatible; v15 cache explicitly
    // sets false until a valid count is published, never claiming unknown is zero.
    public bool? HasSnapshot {get;init;}
    public string SnapshotState {get;init;}="";
    public string SnapshotScope {get;init;}="";
    public DateTimeOffset? SnapshotUtc {get;init;}
    public double? SnapshotAgeMs {get;init;}
    public bool SnapshotStale {get;init;}
    public bool SnapshotRefreshPending {get;init;}
    public string SnapshotErrorKind {get;init;}="";
    public int TotalDevices { get; init; }
    public int IdleDevices { get; init; }
    public int LeasedDevices { get; init; }
    public int RegisteringDevices { get; init; }
    public int PreparingHeaders { get; init; }
    public int WaitingRegistration {get;init;}
    public int WaitingHeaders {get;init;}
    public int IncompleteDevices { get; init; }
    public int PendingDeletion { get; init; }
    public long CleanupFailures { get; init; }
}
