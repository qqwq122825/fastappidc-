namespace SingleProcessPreview;

// A static illustration of three fictional batches. Reading time in any order
// always gives the same snapshot. No per-item state or runtime action exists.
internal readonly record struct CapacitySnapshot(int Seconds, int Total, int Available,
    int Draining, int Shortfall, string Note);

internal static class CapacityScenario
{
    internal static IReadOnlyList<int> Points { get; } = Array.AsReadOnly(new[] { 0, 30, 32, 60, 62 });

    internal static CapacitySnapshot At(int seconds)
    {
        if (seconds is < 0 or > 62) throw new ArgumentOutOfRangeException(nameof(seconds));
        // The initial 200 remain present through second 59. At second 32, half
        // stop accepting new work. Both halves expire together at second 60.
        return seconds switch
        {
            < 30 => new(seconds, 200, 200, 0, 0, "首批 200 个全部可用，有效期 60 秒。"),
            < 32 => new(seconds, 200, 200, 0, 0, "首批距离到期还有约 30 秒，已标记补充。"),
            < 60 => new(seconds, 300, 200, 100, 0, "新增 100 个。首批中的 100 个停止接收新任务，保留至到期。"),
            < 62 => new(seconds, 100, 100, 0, 100, "首批 200 个同时到期。第 32 秒补入的 100 个仍可用，距目标差 100 个。"),
            _    => new(seconds, 200, 200, 0, 0, "再补入 100 个，恢复到目标 200 个。")
        };
    }

    internal static bool Check()
    {
        int shortSeconds = 0;
        for (int t = 0; t <= 62; t++)
        {
            var s = At(t);
            if (s.Seconds != t || s.Total is < 0 or > 300 || s.Available is < 0 or > 200 ||
                s.Draining < 0 || s.Available + s.Draining != s.Total || s.Shortfall != 200 - s.Available ||
                string.IsNullOrWhiteSpace(s.Note) || At(t) != s) return false;
            if (s.Shortfall != 0) shortSeconds++;
        }
        foreach (var (t, total, available, draining, shortfall) in new[]
        {
            (0,200,200,0,0), (29,200,200,0,0), (30,200,200,0,0), (31,200,200,0,0),
            (32,300,200,100,0), (59,300,200,100,0), (60,100,100,0,100),
            (61,100,100,0,100), (62,200,200,0,0)
        })
        {
            var s = At(t);
            if ((s.Total,s.Available,s.Draining,s.Shortfall) != (total,available,draining,shortfall)) return false;
        }
        if (At(29).Note == At(30).Note || shortSeconds != 2 ||
            !Points.SequenceEqual(new[] { 0, 30, 32, 60, 62 })) return false;
        foreach (int t in new[] { -1, 63, int.MinValue, int.MaxValue })
        {
            try { At(t); return false; }
            catch (ArgumentOutOfRangeException) { }
        }
        return true;
    }
}
