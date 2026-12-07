using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SingleProcessPreview;

// --self-test only. No UI, child process, external network, or persistent test data.
// The failing check's number is the process exit code. Never print a shared link or key.
internal static class PreviewSelfTest
{
    private const string Sample = "{\"state\":\"sample\"}";

    internal static async Task<int> RunAsync()
    {
        if (!WebHostPolicyTests.Check()) return 728;
        int step = 10;
        try
        {
            using var client = new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = false, UseProxy = false, UseCookies = false
            }) { Timeout = TimeSpan.FromSeconds(5) };

            string oldKey;
            // 10-13: start on loopback, validate the link, embedded page, and idle state.
            await using (var server = await PreviewServer.StartAsync(IPAddress.Loopback))
            {
                step = 11;
                var (origin, key) = ParseLocalLink(server.Link);
                oldKey = key;
                step = 12;
                var page = await SendAsync(client, origin + "/");
                if (page.Status != 200 || string.IsNullOrWhiteSpace(page.Csp) ||
                    !page.Body.Contains("本次会话", StringComparison.Ordinal) ||
                    new[] { "./snapshot", "./task/state/", "./task/upload", "./task/control", "./login", "访问密码", "账号", "密码", "耗时(ms)" }
                        .Any(item => !page.Body.Contains(item, StringComparison.Ordinal)) ||
                    page.Body.Contains(key, StringComparison.Ordinal)) return step;

                string read = origin + "/snapshot", write = origin + "/view";
                step = 13;
                if (!Matches(await SendAsync(client, read, key), "idle")) return step;

                // 14-20: reads and writes require a header key, writes also require this origin.
                step = 14;
                if (!Denied((await SendAsync(client, read)).Status)) return step;
                step = 15;
                var badKey = (key[0] == 'A' ? "B" : "A") + key[1..];
                if (!Denied((await SendAsync(client, read, badKey)).Status)) return step;
                step = 16;
                if (!Denied((await SendAsync(client, write, null, Sample, origin)).Status)) return step;
                step = 17;
                if (!Denied((await SendAsync(client, write, badKey, Sample, origin)).Status)) return step;
                step = 18;
                if (!Denied((await SendAsync(client, write, key, Sample)).Status)) return step;
                step = 19;
                if (!Denied((await SendAsync(client, write, key, Sample, "https://invalid.example")).Status)) return step;
                step = 20;
                if ((await SendAsync(client, origin + "/unknown", key)).Status != 404) return step;

                // 21-27: reject unsupported media, oversized or malformed bodies and extra fields.
                step = 21;
                if ((await SendAsync(client, write, key, Sample, origin, "text/plain")).Status != 415) return step;
                step = 22;
                if ((await SendAsync(client, write, key, Sample.PadRight(129), origin)).Status != 413) return step;
                step = 23;
                foreach (string invalid in new[] { "", "{", "{\"state\":\"history\"}",
                             "{\"state\":\"other\"}", "{\"state\":\"sample\",\"extra\":1}" })
                {
                    var rejected = await SendAsync(client, write, key, invalid, origin);
                    if (rejected.Status != 400) return step;
                    step++;
                }

                // 28-30: a retired view is rejected without changing the current session.
                step = 28;
                if (PreviewState.Current.State != "idle") return step;
                step = 29;
                try { PreviewState.Set("history"); return step; }
                catch (ArgumentOutOfRangeException) { }
                if (!Matches(await SendAsync(client, read, key), "idle")) return step;
                step = 30;
                PreviewState.Set("idle");
                if (!Matches(await SendAsync(client, read, key), "idle")) return step;

                // 31-36: each accepted browser change is visible to the local model and on GET.
                step = 31;
                foreach (string mode in new[] { "sample", "stale", "idle" })
                {
                    var updated = await SendAsync(client, write, key, JsonSerializer.Serialize(new { state = mode }), origin);
                    if (!Matches(updated, mode) || PreviewState.Current.State != mode) return step;
                    step++;
                    if (!Matches(await SendAsync(client, read, key), mode)) return step;
                    step++;
                }
                step = 43;
                var stats = origin + "/simulation";
                if (!Denied((await SendAsync(client, stats)).Status) ||
                    !Denied((await SendAsync(client, stats, badKey)).Status)) return step;
                step = 44;
                if ((await SendAsync(client, stats, key, Sample, origin)).Status != 404) return step;
                var numbers = new VirtualSimulation(3, 1, 1000, 1, 7);
                numbers.Advance(60000, 100);
                try { SimulationView.Capture(numbers, "已完成", 2, 2000); return step; }
                catch (InvalidDataException) { }
                var outstanding = SimulationView.Capture(numbers, "正在收尾", 1, 2000);
                if (outstanding is not { Completed: 3, Committed: 1, Pending: 2, TimedOut: 3 }) return step;
                SimulationView.Failed(outstanding);
                if (SimulationView.Current is not { Status: "写入中断", Committed: 1, Pending: 2 }) return step;
                var verified = SimulationView.Capture(numbers, "已完成", 3, 2000);
                SimulationView.Failed(verified);
                if (SimulationView.Current is not { Status: "写入中断", Completed: 3, TimedOut: 3, Active: 0 }) return step;
                SimulationView.Publish(verified);
                step = 45;
                var summary = await SendAsync(client, stats, key);
                if (summary.Status != 200 || !page.Body.Contains("./simulation", StringComparison.Ordinal)) return step;
                using (var body = JsonDocument.Parse(summary.Body))
                {
                    var view = body.RootElement;
                    if (view.GetProperty("rate").GetDouble() != 0 ||
                        view.GetProperty("headersRenewed").GetInt32() < 0 || view.GetProperty("devicesRetired").GetInt32() < 0 ||
                        view.EnumerateObject().Any(field => field.Name != "status" && field.Value.ValueKind != JsonValueKind.Number) || view.GetProperty("pending").GetInt32() != 0 || view.GetProperty("committed").GetInt32() != 3 || view.GetProperty("completed").GetInt32() != 3 ||
                        view.GetProperty("retries").GetInt32() != 3 || view.GetProperty("timeoutEvents").GetInt32() != 6 ||
                        view.GetProperty("timedOut").GetInt32() != 3 || view.GetProperty("active").GetInt32() != 0) return step;
                }
                step = 46;
                SimulationView.Clear();
                using (var cleared = JsonDocument.Parse((await SendAsync(client, stats, key)).Body))
                    if (cleared.RootElement.GetProperty("total").GetInt32() != 0) return step;
                step = 37; // clean shutdown of first listener
            }

            // 38-42: a fresh listener must reject the previous link, even on port reuse.
            step = 38;
            await using (var next = await PreviewServer.StartAsync(IPAddress.Loopback))
            {
                step = 39;
                var (origin, key) = ParseLocalLink(next.Link);
                if (key == oldKey) return step;
                step = 40;
                if (!Denied((await SendAsync(client, origin + "/snapshot", oldKey)).Status)) return step;
                step = 41;
                if (!Matches(await SendAsync(client, origin + "/snapshot", key), "idle")) return step;
                step = 42;
            }
            return 0;
        }
        catch (Exception error)
        {
            // CI distinguishes a transport or setup error from an unexpected HTTP result.
            if (error is HttpRequestException) return step + 100;
            if (error is OperationCanceledException) return step + 150;
            return step + 50;
        }
    }

    private static (string Origin, string Key) ParseLocalLink(string link)
    {
        var uri = new Uri(link, UriKind.Absolute);
        if (uri.Scheme != "http" || uri.Host != "127.0.0.1" || uri.Port <= 0 ||
            uri.UserInfo.Length != 0 || uri.PathAndQuery != "/" ||
            !Regex.IsMatch(uri.Fragment, "^#[a-zA-Z0-9_-]{43}$"))
            throw new InvalidOperationException("Invalid loopback preview link.");
        return (uri.GetLeftPart(UriPartial.Authority), uri.Fragment[1..]);
    }

    private static bool Denied(int status) => status is 401 or 403;

    private static bool Matches(Reply reply, string state)
    {
        if (reply.Status != 200) return false;
        using var json = JsonDocument.Parse(reply.Body);
        var root = json.RootElement;
        if (root.EnumerateObject().Count() != 5 || root.GetProperty("state").GetString() != state ||
            !root.GetProperty("updatedAt").TryGetDateTimeOffset(out _) ||
            string.IsNullOrWhiteSpace(root.GetProperty("session").GetString())) return false;
        var completed = root.GetProperty("completed");
        var total = root.GetProperty("total");
        return state == "sample"
            ? completed.GetInt32() == 42 && total.GetInt32() == 120
            : completed.ValueKind == JsonValueKind.Null && total.ValueKind == JsonValueKind.Null;
    }

    private readonly record struct Reply(int Status, string Body, string Csp);

    private static async Task<Reply> SendAsync(HttpClient client, string url, string? key = null,
        string? json = null, string? origin = null, string mediaType = "application/json")
    {
        using var request = new HttpRequestMessage(json is null ? HttpMethod.Get : HttpMethod.Post, url);
        if (key is not null) request.Headers.Add("X-Preview-Key", key);
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (json is not null)
        {
            // Match the browser's exact media type. StringContent would append a charset.
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json));
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
        }
        using var response = await client.SendAsync(request);
        string csp = response.Headers.TryGetValues("Content-Security-Policy", out var values)
            ? string.Join(" ", values) : "";
        return new((int)response.StatusCode, await RowViewContractTests.ReadBodyAsync(response), csp);
    }
}
