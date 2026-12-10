using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;

namespace OfflineTaskUiHost;

// Process-local managed Socket counters. Includes loopback, excludes native sockets,
// child processes and packet headers/retransmits. No packet capture or administrator rights.
internal sealed class ProcessNetworkSpeed : EventListener
{
    private readonly object sync = new();
    private readonly CounterRate upload = new();
    private readonly CounterRate download = new();

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "System.Net.Sockets")
            EnableEvents(source, EventLevel.LogAlways, EventKeywords.All,
                new Dictionary<string, string?> { ["EventCounterIntervalSec"] = "1" });
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        // EventListener may call overrides during its base constructor.
        if (sync is null || e.EventName != "EventCounters" || e.Payload?.Count != 1 ||
            e.Payload[0] is not IDictionary<string, object> payload ||
            !payload.TryGetValue("Name", out var name) ||
            !payload.TryGetValue("Mean", out var mean)) return;
        var counter = name as string;
        if (counter is not ("bytes-sent" or "bytes-received")) return;
        if (!double.TryParse(Convert.ToString(mean, CultureInfo.InvariantCulture),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var total) ||
            !double.IsFinite(total) || total < 0) return;
        lock (sync)
            (counter == "bytes-sent" ? upload : download).Observe(total, Stopwatch.GetTimestamp());
    }

    internal (double? Upload, double? Download) ReadRates()
    {
        lock (sync)
        {
            var now = Stopwatch.GetTimestamp();
            return (upload.Read(now), download.Read(now));
        }
    }

    internal string DisplayText()
    {
        lock (sync)
        {
            var now = Stopwatch.GetTimestamp();
            return $"本 EXE · 上传 ↑ {FormatRate(upload.Read(now))} · 下载 ↓ {FormatRate(download.Read(now))}";
        }
    }

    internal static string FormatRate(double? value)
    {
        if (value is not double rate || !double.IsFinite(rate) || rate < 0) return "—";
        string[] units = ["B/s", "KiB/s", "MiB/s", "GiB/s", "TiB/s"];
        var unit = 0;
        while (rate >= 1024 && unit < units.Length - 1) { rate /= 1024; unit++; }
        return rate.ToString(unit == 0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}

// Caller owns synchronization; time is monotonic. First sample establishes baseline.
internal sealed class CounterRate
{
    private double? previous;
    private long previousAt;
    private double? rate;

    internal void Observe(double total, long now)
    {
        if (!double.IsFinite(total) || total < 0) return;
        if (previous.HasValue && now <= previousAt) return;
        rate = previous.HasValue && total >= previous.Value
            ? (total - previous.Value) / ((now - previousAt) / (double)Stopwatch.Frequency)
            : null;
        previous = total;
        previousAt = now;
    }

    internal double? Read(long now) => previous.HasValue && now >= previousAt &&
        (now - previousAt) / (double)Stopwatch.Frequency <= 3.5 ? rate : null;
}
