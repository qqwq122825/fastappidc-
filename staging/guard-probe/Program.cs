using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Node.Engine.Apple;
using Node.Engine.Verification;

// ── 同一输入、同一命令，对比"放宽"与"收紧"后的公共头行为 ──
// 步骤1：无设备取头（device=null）        放宽: 走 shared 槽位发出 get_headers；收紧: 抛异常
// 步骤2：直接对 shared 槽位取头          放宽: 正常请求；                收紧: 槽位护栏拒绝
// 步骤3：正常设备取头（对照）             两边都必须成功请求（证明主路径没被破坏）

const string HeadersJson = """
{"result":"Headers","X-Apple-I-MD":"000000-00000-00000-00000-000000000000000000000","X-Apple-I-MD-M":"abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGHIJKLMNOPQRSTUV","X-Apple-I-MD-RINFO":"17106176"}
""";

static string HeaderBlock(NetworkStream stream)
{
    var buffer = new List<byte>(2048);
    var one = new byte[1];
    var deadline = DateTime.UtcNow.AddSeconds(20);
    while (DateTime.UtcNow < deadline)
    {
        int read;
        try { read = stream.Read(one, 0, 1); } catch { return null; }
        if (read <= 0) return null;
        buffer.Add(one[0]);
        var n = buffer.Count;
        if (n >= 4 && buffer[n - 4] == 13 && buffer[n - 3] == 10 && buffer[n - 2] == 13 && buffer[n - 1] == 10)
            return Encoding.ASCII.GetString(buffer.ToArray());
    }
    return null;
}

static void Respond(NetworkStream stream, int code, string reason, string body)
{
    var payload = Encoding.UTF8.GetBytes(body ?? "");
    var head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: text/xml\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
    try
    {
        var bytes = Encoding.ASCII.GetBytes(head);
        stream.Write(bytes, 0, bytes.Length);
        if (payload.Length > 0) stream.Write(payload, 0, payload.Length);
        stream.Flush();
    }
    catch { }
}

int fetches = 0, sockets = 0;
var origin = new TcpListener(IPAddress.Loopback, 0); origin.Start();
var port = ((IPEndPoint)origin.LocalEndpoint).Port;
var stop = new CancellationTokenSource();
_ = Task.Run(async () =>
{
    while (!stop.IsCancellationRequested)
    {
        try
        {
            var client = await origin.AcceptTcpClientAsync(stop.Token);
            Interlocked.Increment(ref sockets);
            _ = Task.Run(() =>
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var head = HeaderBlock(stream);
                    if (head is null) return;
                    if (head.Contains("Upgrade:", StringComparison.OrdinalIgnoreCase)) { Respond(stream, 501, "Not Implemented", ""); return; }
                    if (head.Split('\n')[0].Contains("/v3/get_headers")) { Interlocked.Increment(ref fetches); Respond(stream, 200, "OK", HeadersJson); return; }
                    Respond(stream, 404, "Not Found", "");
                }
            });
        }
        catch { break; }
    }
});

var root = Path.Combine(Path.GetTempPath(), "guard-probe-" + Guid.NewGuid().ToString("N")[..8]);
var dir = Path.Combine(root, "devices");
Directory.CreateDirectory(dir);
var settings = new AppleVerificationSettings
{
    DeviceDirectory = dir,
    AnisetteOrigins = ["http://127.0.0.1:" + port],
    GsaLookup = new Uri("http://127.0.0.1:" + port + "/lookup"),
    ExtraCaPem = null,
    HeaderLifetime = TimeSpan.FromHours(1),
    Gateway = null
};
var store = new AppleDeviceStateStore(dir);
// shared 与 slot-0 都预先 provision 好：让"放宽"分支不需要 WS 也能取到头
foreach (var slot in new[] { "shared", "slot-0" })
{
    var identity = store.LoadOrCreate(slot);
    identity.AdiPb = Convert.ToBase64String(new byte[32]);
    store.Save(slot, identity);
}
var anisette = new AppleAnisetteClient(settings);
var source = new AppleHeadersSource(anisette, settings);
var stages = new RequestStageRunner(TimeSpan.FromSeconds(15));

string Describe(Action action)
{
    var before = Volatile.Read(ref fetches);
    try { action(); return $"NO_THROW；本次 get_headers 命中={Volatile.Read(ref fetches) - before}"; }
    catch (Exception error) { return $"THROW {error.GetType().Name}: {error.Message}"; }
}

Console.WriteLine("=== 步骤1：无设备取头 AppleHeadersSource.GetAsync(device:null) ===");
Console.WriteLine("  " + Describe(() => source.GetAsync(null, stages, CancellationToken.None).GetAwaiter().GetResult()));

Console.WriteLine("=== 步骤2：直接对 shared 槽位取头 GetHeadersAsync(\"shared\") ===");
Console.WriteLine("  " + Describe(() =>
{
    var identity = store.LoadOrCreate("shared");
    anisette.GetHeadersAsync("shared", identity, null, CancellationToken.None, stages).GetAwaiter().GetResult();
}));

Console.WriteLine("=== 步骤3（对照）：正常设备取头 ===");
var slotIdentity = store.LoadOrCreate("slot-0");
var seedHeaders = new ApplePublicHeaders("md0", "mdm0", "1", "lu0", slotIdentity.DeviceId,
    slotIdentity.Profile.ClientInfo, slotIdentity.Profile.UserAgent, "en_US", "US");
var context = new AppleDeviceContext("slot-0", slotIdentity.Profile, seedHeaders, Stopwatch.GetTimestamp(), "", false, 5);
var device = new RegisteredDevice(slotIdentity.DeviceId, DateTimeOffset.UtcNow, context);
for (var i = 0; i < context.ReuseLimit; i++) context.ClaimPreparedAsync(CancellationToken.None, stages).GetAwaiter().GetResult();
Console.WriteLine("  " + Describe(() =>
{
    var headers = source.GetAsync(device, stages, CancellationToken.None).GetAwaiter().GetResult();
    if (headers is null) throw new InvalidOperationException("返回空头");
}));

stop.Cancel(); origin.Stop();
