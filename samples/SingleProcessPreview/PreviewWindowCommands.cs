namespace SingleProcessPreview;

/// <summary>Window adapter for the original single-process preview wire format.</summary>
internal interface IPreviewWindowCommands
{
    WebTaskState GetWebState(int category);
    bool ApplyWebCommand(WebTaskCommand command);
}

// The contract has no server paths, file names, authentication protocols or remote targets.
internal sealed record WebTaskCommand(string Action, int Rows = 1, int Concurrency = 3,
    int TimeoutSeconds = 5, int Retries = 1, int Speed = 0, bool AutoPrefetch = true)
{
    public int HeaderUses { get; init; } = 5;
    public int DeviceUses { get; init; } = 29;
}

internal sealed record WebTaskState(string Selection, int Rows, int Concurrency, int TimeoutSeconds, int Retries,
    int Speed, bool AutoPrefetch, bool CanStart, bool CanPause, bool CanResume, bool CanStop, bool CanClear,
    RowView[] Items)
{
    public bool CanExport { get; init; }
    public int HeaderUses { get; init; } = 5;
    public int DeviceUses { get; init; } = 29;
}
