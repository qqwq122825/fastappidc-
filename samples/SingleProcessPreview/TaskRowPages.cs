namespace SingleProcessPreview;

// The desktop grid and HTTP API share this projection. Capture on the UI thread
// between simulation advances, then materialize each bounded page only if requested.
internal sealed class TaskRowPages
{
    private readonly SimulatedResult[][] snapshots = Enumerable.Range(0, 9)
        .Select(_ => Array.Empty<SimulatedResult>()).ToArray();
    private readonly RowView[]?[] views = new RowView[9][];
    private SyntheticLabels? labels;
    private int deviceMax;

    internal void Capture(VirtualSimulation? model, SyntheticLabels? taskLabels)
    {
        for (int i = 0; i < snapshots.Length; i++) snapshots[i] = model?.Recent(i) ?? [];
        Array.Clear(views);
        labels = model == null ? null : taskLabels;
        deviceMax = model?.DeviceUses ?? 0;
    }

    internal RowView[] Get(int category)
    {
        if ((uint)category >= (uint)snapshots.Length) throw new ArgumentOutOfRangeException(nameof(category));
        if (views[category] is {} cached) return cached;
        var page = snapshots[category];
        if (page.Length == 0) return views[category] = [];
        var items = new RowView[page.Length];
        for (int i = 0; i < page.Length; i++) items[i] = Project(page[i]);
        return views[category] = items;
    }

    private RowView Project(SimulatedResult row)
    {
        string reason = row.Reason;
        if (row.Unavailable503Count > 0) reason += $" · 本行模拟 503 共 {row.Unavailable503Count} 次";
        if (row.IngressFaultCount > 0) reason += $" · 本行入口故障 {row.IngressFaultCount} 次";
        // Attempts reuse the same slot/entry. An ingress fault does not count as a switch.
        return new RowView(row.Number, labels?.Account(row.Number) ?? $"demo{row.Number:D8}",
            labels?.Password(row.Number) ?? $"mock{row.Number:D8}", row.Outcome, row.ElapsedMs,
            row.TimeoutCount, 0, row.Retries + 1, new DeviceUsage(row.DeviceUseCount, deviceMax), reason);
    }
}
