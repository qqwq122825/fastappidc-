using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace SingleProcessPreview;

// Only called by the packaged self-test, with a live STA dashboard and its temporary DB directory.
// Drive the same loopback HTTP contract as the embedded page; no real addresses or credentials.
internal sealed partial class DashboardWebTest : IAsyncDisposable
{
    internal sealed class Failure(int code) : Exception
    {
        internal int Code { get; } = code;
    }

    private static void Check(bool ok, int step) { if (!ok) throw new Failure(step); }
    private readonly PreviewServer server;
    private readonly HttpClient client = MakeClient(true), anonymous = MakeClient(false);
    private static HttpClient MakeClient(bool cookies) => new(new SocketsHttpHandler
        { UseProxy = false, AllowAutoRedirect = false, UseCookies = cookies, Expect100ContinueTimeout = TimeSpan.FromSeconds(4) }) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly string origin;

    private DashboardWebTest(PreviewServer server)
    {
        this.server = server;
        var uri = new Uri(server.Address);
        Check(uri.Host == "127.0.0.1" && uri.Scheme == "http" && string.IsNullOrEmpty(uri.Fragment) &&
            string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.UserInfo), 600);
        origin = uri.GetLeftPart(UriPartial.Authority);
    }

    internal static async Task<DashboardWebTest> Open(DashboardForm form)
    {
        // Exercise the product's explicit-port path without reserving an actual user's configured port.
        int chosen;
        using (var candidate = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            candidate.Start();
            chosen = ((IPEndPoint)candidate.LocalEndpoint).Port;
        }
        var instance = new DashboardWebTest(await PreviewServer.StartAsync(IPAddress.Loopback, form, chosen));
        try { Check(new Uri(instance.origin).Port == chosen, 624); await instance.Login(); return instance; }
        catch { await instance.DisposeAsync(); throw; }
    }

    private async Task Login()
    {
        // Keep the occupied socket live. Binding that exact port must fail without publishing another URL.
        int occupied = new Uri(origin).Port;
        bool rejected = false;
        try { await using var duplicate = await PreviewServer.StartAsync(IPAddress.Loopback, port: occupied); }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException) { rejected = true; }
        Check(rejected, 624);
        var status = await Send("/auth");
        Check(status.Code == 200 && !IsLoggedIn(status.Body), 625);
        const string login = "{\"password\":\"mtx123\"}";
        Check((await Send("/login", login, sameOrigin: false)).Code == 403 &&
            (await Send("/login", "{\"password\":\"wrong\"}")).Code == 401, 626);
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(login));
        content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        using var request = Request("/login", content);
        using var response = await client.SendAsync(request);
        Check((int)response.StatusCode == 200 && response.Headers.TryGetValues("Set-Cookie", out var values) &&
            values.Any(value => value.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
                value.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase)), 627);
        await RowViewContractTests.ReadBodyAsync(response);
        status = await Send("/auth");
        Check(status.Code == 200 && IsLoggedIn(status.Body), 628);
    }

    private static bool IsLoggedIn(string text)
    {
        using var json = JsonDocument.Parse(text);
        return json.RootElement.GetProperty("authenticated").GetBoolean();
    }

    // Offsets, opposite order, and leading zeroes expose accidental ordinal-based reconstruction.
    private static string Account(int row) => "demo" + (row + 100).ToString("D6", CultureInfo.InvariantCulture);
    private static string Password(int row) => "mock" + (800 - row).ToString("D5", CultureInfo.InvariantCulture);
    private static string Pairs(int rows) => "\uFEFF" + string.Join("\r\n",
        Enumerable.Range(1, rows).Select(row => Account(row) + "----" + Password(row))) + "\r\n";
    private const string SmallPair = "demo01----mock002\n";

    private HttpRequestMessage Request(string path, HttpContent? body = null, bool sameOrigin = true)
    {
        var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, origin + path);
        if (body != null)
        {
            request.Content = body;
            if (sameOrigin) request.Headers.Add("Origin", origin);
        }
        return request;
    }

    private async Task<(int Code, string Body)> Send(string path, string? data = null, string type = "application/json",
        bool authenticated = true, bool sameOrigin = true)
    {
        var content = data is null ? null : new ByteArrayContent(Encoding.UTF8.GetBytes(data));
        if (content != null) content.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        using var request = Request(path, content, sameOrigin);
        using var response = await (authenticated ? client : anonymous).SendAsync(request);
        return ((int)response.StatusCode, await RowViewContractTests.ReadBodyAsync(response));
    }

    private async Task<JsonElement> State(int category)
    {
        var reply = await Send("/task/state/" + category);
        Check(reply.Code == 200, 601);
        using var json = JsonDocument.Parse(reply.Body);
        return json.RootElement.Clone();
    }

    private static bool Denied(int code) => code is 401 or 403;
    private const string Upload = "/task/upload", Control = "/task/control";

    // Bounds the wait even if the server rejects the first request before reading its body.
    private sealed class HeldContent(byte[] bytes) : HttpContent
    {
        internal readonly TaskCompletionSource FirstSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override bool TryComputeLength(out long length) { length = bytes.Length; return true; }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(bytes.AsMemory(0, 1));
            await stream.FlushAsync();
            FirstSent.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(6));
            await stream.WriteAsync(bytes.AsMemory(1));
        }
    }

    internal async Task UploadFirst(int rows)
    {
        var empty = await State(0);
        Check(empty.GetProperty("selection").GetString() == "none" && !empty.GetProperty("canStart").GetBoolean(), 602);
        Check(Denied((await Send("/task/state/0", authenticated: false)).Code) &&
            Denied((await Send(Upload, SmallPair, "text/plain", false)).Code) &&
            Denied((await Send(Upload, SmallPair, "text/plain", sameOrigin: false)).Code) &&
            Denied((await Send(Control, "{\"action\":\"clear\"}", authenticated: false)).Code) &&
            Denied((await Send(Control, "{\"action\":\"clear\"}", sameOrigin: false)).Code), 603);

        var slow = new HeldContent(Encoding.UTF8.GetBytes(Pairs(rows)));
        slow.Headers.ContentType = MediaTypeHeaderValue.Parse("text/plain; charset=utf-8");
        using var first = Request(Upload, slow);
        // Kestrel asks for the body after reserving the upload slot. This avoids racing two new clients.
        first.Headers.ExpectContinue = true;
        var sending = client.SendAsync(first);
        bool exclusive = false;
        try
        {
            await slow.FirstSent.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var timer = Stopwatch.StartNew();
            do
            {
                var other = await Send(Upload, "invalid fixture", "text/plain");
                if (other.Code == 429) { exclusive = true; break; }
                Check(other.Code == 400, 604);
                await Task.Delay(30);
            } while (timer.ElapsedMilliseconds < 3000);
        }
        finally { slow.Release.TrySetResult(); }
        using var firstReply = await sending;
        Check(exclusive && (int)firstReply.StatusCode == 200, 605);
        using var json = JsonDocument.Parse(await RowViewContractTests.ReadBodyAsync(firstReply));
        Check(json.RootElement.GetProperty("rows").GetInt32() == rows, 606);

        foreach (string invalid in new[] { "label----mock1", SmallPair + "demo2----invalid",
                     "demo123456789----mock2", "ROW-00000001" })
            Check((await Send(Upload, invalid, "text/plain")).Code == 400, 607);
        Check((await Send(Upload, SmallPair, "application/json")).Code == 415, 608);
        Check((await Send(Control, "{\"action\":\"clear\"}".PadRight(8192))).Code == 413, 609);
        // Extra destination fields cannot turn a simulation start into an outbound request.
        Check((await Send(Control, StartCommand(3).TrimEnd('}') + ",\"endpoint\":\"fixture.invalid\"}")).Code == 400 &&
            (await Send(Control, StartCommand(257))).Code == 400, 610);
        var accepted = await State(0);
        Check(accepted.GetProperty("selection").GetString() == "upload" && accepted.GetProperty("canStart").GetBoolean()
            && !accepted.GetProperty("canStop").GetBoolean() && accepted.GetProperty("items").GetArrayLength() == 0, 611);
    }

    private static string StartCommand(int concurrency) => JsonSerializer.Serialize(new {
        action = "start", rows = 1, concurrency, timeoutSeconds = 1, retries = 1, speed = 4,
        autoPrefetch = true, headerUses = 3, deviceUses = 4
    });

    internal async Task Paused()
    {
        var state = await State(0);
        Check(state.GetProperty("canResume").GetBoolean() && !state.GetProperty("canStart").GetBoolean() &&
            state.GetProperty("canStop").GetBoolean(), 612);
        var rows = state.GetProperty("items");
        Check(rows.GetArrayLength() > 0 && rows.EnumerateArray().All(RowMatchesInput), 613);
        Check((await Send(Upload, SmallPair, "text/plain")).Code == 409 &&
            (await Send(Control, StartCommand(3))).Code == 409, 614);
    }

    private static bool RowMatchesInput(JsonElement row)
    {
        int n = row.GetProperty("number").GetInt32();
        return n >= 1 && n <= 300 && row.GetProperty("account").GetString() == Account(n) &&
            row.GetProperty("password").GetString() == Password(n);
    }

    internal async Task Command(string action)
    {
        var reply = await Send(Control, JsonSerializer.Serialize(new { action }));
        Check(reply.Code == 200, 615);
    }

    internal async Task UploadAndStart(int rows)
    {
        var reply = await Send(Upload, Pairs(rows), "text/plain");
        Check(reply.Code == 200, 616);
        using var json = JsonDocument.Parse(reply.Body);
        Check(json.RootElement.GetProperty("rows").GetInt32() == rows, 617);
        Check((await Send(Control, StartCommand(16))).Code == 200, 618);
    }

    internal async Task<int> VerifyTimeoutRows(DataGridView grid)
    {
        var state = await State(7);
        var items = state.GetProperty("items");
        Check(state.GetProperty("selection").GetString() == "upload" &&
            state.GetProperty("headerUses").GetInt32() == 3 && state.GetProperty("deviceUses").GetInt32() == 4 &&
            items.GetArrayLength() == 100 && grid.Rows.Count == 100, 619);
        var numbers = new HashSet<int>();
        int i = 0;
        foreach (var item in items.EnumerateArray())
        {
            int n = item.GetProperty("number").GetInt32();
            var row = grid.Rows[i++];
            CheckTimeoutDetails(item, row.Cells);
            Check(numbers.Add(n) && RowMatchesInput(item) && item.GetProperty("outcome").GetString() == "超时" &&
                !string.IsNullOrWhiteSpace(item.GetProperty("reason").GetString()) &&
                Convert.ToInt32(row.Cells[0].Value, CultureInfo.InvariantCulture) == n &&
                Equals(row.Cells[1].Value, Account(n)) && Equals(row.Cells[2].Value, Password(n)) &&
                Equals(row.Cells[3].Value, "超时"), 620);
        }
        var none = await State(1);
        Check(none.GetProperty("items").GetArrayLength() == 0, 621);
        var summary = await Send("/simulation");
        Check(summary.Code == 200, 622);
        using var json = JsonDocument.Parse(summary.Body);
        var view = json.RootElement;
        Check(view.GetProperty("completed").GetInt32() == 300 && view.GetProperty("committed").GetInt32() == 300 &&
            view.GetProperty("rate").GetDouble() == 0 && view.GetProperty("pending").GetInt32() == 0 &&
            view.GetProperty("headersRenewed").GetInt32() > 0 && view.GetProperty("devicesRetired").GetInt32() > 0, 623);
        return numbers.Count;
    }

    internal async Task<int> VerifyExports()
    {
        const string all = "/task/export/0", category = "/task/export/7";
        Check(Denied((await Send(all, authenticated: false)).Code) &&
            Denied((await Send(category, authenticated: false)).Code), 631);

        string[] expected = Enumerable.Range(1, 300).Select(row => Account(row) + "----" + Password(row)).ToArray();
        static List<string> ReadRows(Stream stream)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, true);
            List<string> lines = [];
            while (reader.ReadLine() is {} line) lines.Add(line);
            return lines;
        }
        static bool Attachment(HttpResponseMessage response) =>
            response.StatusCode == HttpStatusCode.OK &&
            response.Content.Headers.ContentDisposition?.DispositionType == "attachment";

        using var one = await client.GetAsync(origin + category);
        Check(Attachment(one), 632);
        using var text = await one.Content.ReadAsStreamAsync();
        Check(ReadRows(text).SequenceEqual(expected), 633);

        using var download = await client.GetAsync(origin + all);
        Check(Attachment(download), 634);
        using var zip = new ZipArchive(new MemoryStream(await download.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
        string[] names = ["密码正确.txt", "密码错误.txt", "未激活.txt", "锁定.txt", "双重验证.txt", "不存在.txt", "超时.txt", "其他.txt"];
        Check(zip.Entries.Count == names.Length && names.All(name => zip.GetEntry(name) != null), 635);
        List<string> combined = [];
        foreach (var entry in zip.Entries)
        {
            Check(entry.Name == "超时.txt" || entry.Length == 0, 635);
            using var data = entry.Open();
            combined.AddRange(ReadRows(data));
        }
        Check(combined.SequenceEqual(expected), 636);
        return combined.Count;
    }

    internal async Task Logout()
    {
        Check((await Send("/logout", "{}")).Code == 200, 629);
        var status = await Send("/auth");
        Check(status.Code == 200 && !IsLoggedIn(status.Body) && Denied((await Send("/task/state/0")).Code), 630);
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        anonymous.Dispose();
        await server.DisposeAsync();
    }
}
