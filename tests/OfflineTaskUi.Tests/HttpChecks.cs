using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Node.Contracts.Ui;

namespace OfflineTaskUi.Tests;

internal static class HttpChecks
{
    private static readonly HashSet<string> Forbidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "ec", "hsc", "au", "appleRawReason", "spd", "spdDiagnostic", "deviceModel", "deviceOsVersion", "deviceId",
        "proxyAddress", "srp", "srpUs", "srpElapsedMs", "businessCode", "stage"
    };
    private static void SafeKeys(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Array) { foreach (var sub in item.EnumerateArray()) SafeKeys(sub); }
        if (item.ValueKind != JsonValueKind.Object) return;
        foreach (var p in item.EnumerateObject())
        {
            Program.Check(!Forbidden.Contains(p.Name), "protocol key in wire response");
            SafeKeys(p.Value);
        }
    }
    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        using var parsed = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        SafeKeys(parsed.RootElement);
        return parsed.RootElement.Clone();
    }
    internal static async Task Run(PausedFixture fake)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Error);
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        TaskWeb.Map(app, fake, ctx => ctx.Request.Headers["X-Fixture-Session"].ToString() switch
            { "alpha" => PausedFixture.OwnerA, "beta" => PausedFixture.OwnerB, _ => (Guid?)null },
            async (owner, input, ct) =>
            {
                using var reader = new StreamReader(input, Encoding.UTF8, leaveOpen: true);
                if (await reader.ReadToEndAsync(ct) != "demo001----mock002") throw new InvalidDataException();
                return fake.StartLocal(owner, "synthetic-test-upload.txt", true).Id;
            });
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(6) };
            async Task<HttpResponseMessage> Send(HttpMethod method, string url, string session = "alpha", object? payload = null,
                bool sendOrigin = true, CancellationToken ct = default)
            {
                using var req = new HttpRequestMessage(method, url);
                req.Headers.TryAddWithoutValidation("X-Fixture-Session", session);
                if (method != HttpMethod.Get && sendOrigin) req.Headers.TryAddWithoutValidation("Origin", address);
                if (payload is not null) req.Content = new StringContent(JsonSerializer.Serialize(payload, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
                return await client.SendAsync(req, ct);
            }
            async Task<JsonElement> Json(HttpMethod verb, string path, object? payload = null, HttpStatusCode expected = HttpStatusCode.OK)
            {
                using var r = await Send(verb, path, payload: payload);
                Program.Check(r.StatusCode == expected, $"{path} status {(int)r.StatusCode}, expected {(int)expected}");
                return await Body(r);
            }
            const string basePath = "/offline/tasks";
            using (var anonymous = await Send(HttpMethod.Get, "/offline/", "")) Program.Check(anonymous.StatusCode == HttpStatusCode.Unauthorized, "HTML requires owner");
            using (var html = await Send(HttpMethod.Get, "/offline/"))
            {
                var pageHtml = await html.Content.ReadAsStringAsync();
                Program.Check(html.StatusCode == HttpStatusCode.OK && pageHtml.Contains("<th>账号</th>") &&
                    pageHtml.Contains("<th>原因文案</th>"), "real HTML row headings");
            }
            var shared = await Json(HttpMethod.Get, basePath + "/" + fake.LastRun);
            Program.Check(shared.GetProperty("phase").GetInt32() == (int)TaskPhase.Cancelled &&
                shared.GetProperty("checkpoint").GetInt64() == 2, "web reads completed desktop task directly");
            var own = PausedFixture.OwnerA;
            using var upload = new HttpRequestMessage(HttpMethod.Post, "/offline/sources");
            upload.Headers.TryAddWithoutValidation("Origin", address);
            upload.Headers.TryAddWithoutValidation("X-Fixture-Session", "alpha");
            upload.Content = new StringContent("demo001----mock002", Encoding.UTF8, "text/plain");
            using var uploaded = await client.SendAsync(upload);
            Program.Check(uploaded.StatusCode == HttpStatusCode.Created, "owner-scoped synthetic upload");
            Guid source = (await Body(uploaded)).GetProperty("sourceId").GetGuid();
            var cmd = new { sourceId = source, options = new SimulationOptions { MaxUnacknowledged = 64 } };
            foreach (int badWindow in new[] { 0, -1, SimulationOptions.MaximumWindow + 1 })
                using (var invalid = await Send(HttpMethod.Post, basePath, payload: new {
                    sourceId = source, options = new SimulationOptions { MaxUnacknowledged = badWindow } }))
                    Program.Check(invalid.StatusCode == HttpStatusCode.BadRequest, "window range rejected by HTTP facade");
            using (var noOrigin = await Send(HttpMethod.Post, basePath, payload: cmd, sendOrigin: false))
                Program.Check(noOrigin.StatusCode == HttpStatusCode.Forbidden, "cross-origin mutation denied");
            using (var foreign = await Send(HttpMethod.Post, basePath, "beta", cmd))
                Program.Check(foreign.StatusCode == HttpStatusCode.NotFound, "foreign sources cannot create runs");
            var start = await Json(HttpMethod.Post, basePath, cmd, HttpStatusCode.Accepted);
            var id = start.GetProperty("id").GetGuid();
            Program.Check(id != Guid.Empty && id != source && fake.LastWindow == 64, "fresh handle and bounded window during preparation");
            string path = basePath + "/" + id;
            var preparing = await Json(HttpMethod.Get, path);
            Program.Check(preparing.GetProperty("phase").GetInt32() == (int)TaskPhase.Preparing &&
                preparing.GetProperty("handedOff").GetInt64() == 0, "initial preparing snapshot");
            using (var other = await Send(HttpMethod.Get, path, "beta"))
            using (var missing = await Send(HttpMethod.Get, basePath + "/" + Guid.NewGuid(), "beta"))
                Program.Check(other.StatusCode == HttpStatusCode.NotFound && other.StatusCode == missing.StatusCode &&
                    await other.Content.ReadAsStringAsync() == await missing.Content.ReadAsStringAsync(), "foreign and unknown are indistinguishable");
            using (var deniedPage = await Send(HttpMethod.Get, path + "/rows", "beta"))
                Program.Check(deniedPage.StatusCode == HttpStatusCode.NotFound, "owner isolation for rows");

            fake.ReleasePreparation(own, id);
            var pause = await Json(HttpMethod.Post, path + "/pause", new { paused = true });
            Program.Check(pause.GetProperty("phase").GetInt32() == (int)TaskPhase.Paused, "pause");
            var page = await Json(HttpMethod.Get, path + "/rows?category=8&page=0&size=10");
            var row = page.GetProperty("items").EnumerateArray().Single();
            string[] fields = ["number", "account", "password", "outcome", "elapsedMs", "timeoutCount", "entrySwitchCount", "attemptCount", "deviceUsage", "reason"];
            var keys = row.EnumerateObject().Select(p => p.Name).ToArray();
            Program.Check(keys.Length == 10 && keys.ToHashSet().SetEquals(fields), "exact ten RowView keys");
            Program.Check(row.GetProperty("reason").GetString() == "其他" && !row.GetRawText().Contains("raw-diagnostic"), "only fixed reason text is exposed");
            var usage = row.GetProperty("deviceUsage");
            var usageKeys = usage.EnumerateObject().Select(x => x.Name).ToArray();
            Program.Check(usageKeys.Length == 2 && usageKeys.ToHashSet().SetEquals(["used", "max"]) &&
                usage.GetProperty("max").GetInt32() == 4 && row.GetProperty("account").GetString() == "demo0001", "nested deviceUsage and labels");

            Guid import = fake.OpenImportFixture(own);
            string imports = basePath + "/" + import;
            foreach (var (cat, fixtureRow) in PausedFixture.ImportRows)
            {
                var response = await Json(HttpMethod.Get, imports + "/rows?category=" + (int)cat);
                var r = response.GetProperty("items").EnumerateArray().Single();
                Program.Check(r.GetProperty("number").GetInt32() == fixtureRow.Number &&
                    r.GetProperty("outcome").GetString() == fixtureRow.Outcome && r.GetProperty("reason").GetString() == fixtureRow.Outcome,
                    "fixed business reason and category " + cat);
            }
            using (var invalidCategory = await Send(HttpMethod.Get, imports + "/rows?category=14"))
                Program.Check(invalidCategory.StatusCode == HttpStatusCode.BadRequest, "category after Skipped rejected");
            using (var importedExport = await Send(HttpMethod.Get, imports + "/export?category=13"))
                Program.Check(importedExport.StatusCode == HttpStatusCode.OK && fake.LastExport == ResultCategory.Skipped, "import category forwarded by export route");

            var blocked = fake.BlockNextPage(import, ResultCategory.Parsed);
            using (var cancelRead = new CancellationTokenSource())
            {
                var waiting = Send(HttpMethod.Get, imports + "/rows?category=9", ct: cancelRead.Token);
                await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
                var during = await Json(HttpMethod.Get, imports);
                Program.Check(during.GetProperty("devicePoolCount").GetInt32() == 0 && during.GetProperty("entryPoolCount").GetInt32() == 2 &&
                    during.GetProperty("inFlightCount").GetInt32() == 0 && during.GetProperty("preparationRetryCount").GetInt64() == 5,
                    "authenticated snapshot completed while a row query was pending");
                cancelRead.Cancel();
                try { using var unexpected = await waiting; throw new InvalidOperationException("cancelled request completed normally"); }
                catch (OperationCanceledException) when (cancelRead.IsCancellationRequested) { }
                await blocked.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(4));
            }
            var drain = await Json(HttpMethod.Post, path + "/cancel");
            Program.Check(drain.GetProperty("phase").GetInt32() == (int)TaskPhase.Draining &&
                drain.GetProperty("handedOff").GetInt64() == 2 && drain.GetProperty("committed").GetInt64() == 1 &&
                drain.GetProperty("pending").GetInt64() == 1 && drain.GetProperty("checkpoint").GetInt64() == 1, "cancel returns before writer drains");
            fake.FinishDrain(own, id);
            var done = await Json(HttpMethod.Get, path);
            Program.Check(done.GetProperty("phase").GetInt32() == (int)TaskPhase.Cancelled && done.GetProperty("pending").GetInt64() == 0 &&
                done.GetProperty("checkpoint").GetInt64() == 2, "finished drain");
            using var export = await Send(HttpMethod.Get, path + "/export?category=8");
            Program.Check(export.StatusCode == HttpStatusCode.OK && (await export.Content.ReadAsStringAsync()).Trim() == "demo0001----mock0009", "stream exported bytes");
            Program.Check(fake.WebCalls >= 7 && fake.WrongThread == 0, "HTTP dispatcher never entered the desktop thread");
        }
        finally { using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4)); await app.StopAsync(deadline.Token); }
    }
}
