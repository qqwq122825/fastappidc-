namespace Node.Contracts;

/// <summary>Live host-wide inventory, independent of any task/history snapshot.</summary>
public sealed record DevicePoolStatus
{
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
