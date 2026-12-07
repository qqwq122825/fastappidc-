namespace Node.Contracts.Ui;

/// <summary>Business fields shared by the task result table and its HTTP representation.</summary>
public sealed record RowView(int Number, string Account, string Password, string Outcome, long ElapsedMs,
    int TimeoutCount, int EntrySwitchCount, int AttemptCount, DeviceUsage DeviceUsage, string Reason);

public readonly record struct DeviceUsage(int Used, int Max);
