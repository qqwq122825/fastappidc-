using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using OfflineTaskUiHost;

static async Task Transfer(int rounds)
{
    var server = new TcpListener(IPAddress.Loopback, 0);
    server.Start();
    try
    {
        using var client = new TcpClient();
        var connect = client.ConnectAsync((IPEndPoint)server.LocalEndpoint);
        using var accepted = await server.AcceptTcpClientAsync();
        await connect;
        var writer = client.GetStream(); var reader = accepted.GetStream();
        byte[] data = new byte[64 * 1024], received = new byte[data.Length];
        for (int i = 0; i < rounds; i++)
        {
            var write = writer.WriteAsync(data).AsTask();
            await reader.ReadExactlyAsync(received);
            await write;
            await Task.Delay(20);
        }
    }
    finally { server.Stop(); }
}

if (args.Contains("--child")) { await Transfer(24); return; }
var count = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL " + name);
    count++; Console.WriteLine("PASS " + name);
}
long f = Stopwatch.Frequency;
var counter = new CounterRate();
Check(counter.Read(f) is null, "uninitialized");
counter.Observe(100, f);
Check(counter.Read(f) is null, "first_sample_is_baseline");
counter.Observe(2148, 3 * f);
Check(counter.Read(3 * f) == 1024, "delta_uses_elapsed_seconds");
counter.Observe(2148, 4 * f);
Check(counter.Read(4 * f) == 0, "idle_is_zero");
Check(counter.Read(8 * f) is null, "stale_not_zero");
counter.Observe(20, 9 * f);
Check(counter.Read(9 * f) is null, "counter_reset_rebaselines");
counter.Observe(1044, 10 * f);
Check(counter.Read(10 * f) == 1024, "recovery_after_reset");
counter.Observe(4000, 10 * f);
Check(counter.Read(10 * f) == 1024, "duplicate_timestamp_ignored");
counter.Observe(4000, 9 * f);
Check(counter.Read(10 * f) == 1024, "backwards_timestamp_ignored");
counter.Observe(double.NaN, 11 * f);
Check(counter.Read(10 * f) == 1024, "nan_ignored");
counter.Observe(-1, 11 * f);
Check(counter.Read(10 * f) == 1024, "negative_ignored");
Check(ProcessNetworkSpeed.FormatRate(null) == "—", "unavailable_format");
Check(ProcessNetworkSpeed.FormatRate(0) == "0 B/s", "zero_format");
Check(ProcessNetworkSpeed.FormatRate(1024) == "1.0 KiB/s", "kib_format");
Check(ProcessNetworkSpeed.FormatRate(1048576) == "1.0 MiB/s", "mib_format");
Check(ProcessNetworkSpeed.FormatRate(double.PositiveInfinity) == "—", "infinity_format");

// Start socket EventSource before listener: covers late subscription to existing sources.
await Transfer(1);
using (var monitor = new ProcessNetworkSpeed())
{
    var ready = Stopwatch.StartNew();
    while (monitor.ReadRates().Upload is null && ready.Elapsed < TimeSpan.FromSeconds(8)) await Task.Delay(100);
    Check(monitor.ReadRates().Upload is not null, "late_subscription_gets_real_counters");
    bool uploadSeen = false, downloadSeen = false;
    var transfer = Transfer(100);
    while (!transfer.IsCompleted)
    {
        var rates = monitor.ReadRates();
        uploadSeen |= rates.Upload > 0; downloadSeen |= rates.Download > 0;
        await Task.Delay(50);
    }
    await transfer;
    await Task.Delay(1100);
    var finalRates = monitor.ReadRates();
    uploadSeen |= finalRates.Upload > 0; downloadSeen |= finalRates.Download > 0;
    Check(uploadSeen, "real_loopback_upload_nonzero");
    Check(downloadSeen, "real_loopback_download_nonzero");
    Console.WriteLine("OBSERVED " + monitor.DisplayText());
    await Task.Delay(2300);
    Check(monitor.ReadRates() is (0, 0), "real_idle_returns_zero");
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    start.ArgumentList.Add("--child");
    using var child = Process.Start(start)!;
    await child.WaitForExitAsync();
    await Task.Delay(1500);
    Check(child.ExitCode == 0 && monitor.ReadRates() is (0, 0), "other_process_socket_traffic_excluded");
}
using (var recreated = new ProcessNetworkSpeed())
{
    await Task.Delay(2500);
    Check(recreated.ReadRates().Upload is not null, "dispose_and_resubscribe");
}
Console.WriteLine($"TOTAL {count} PASS");
