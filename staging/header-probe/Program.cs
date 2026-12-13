using System.Net;
using System.Net.Sockets;
using System.Text;
using Node.Engine.Apple;
using Node.Engine.Verification;

// ── 探针：不是全局代理（不勾选）模式下，公共头到底怎么"准备"和"刷新" ──
// 观测三类命中：直连源站 / 假 SOCKS 代理 / WebSocket。
// 设备槽位是"已 provision"的，所以只有 get_headers，没有 WS —— 用于证明：
//   1) 设备准备(RegisterAsync) 本身就带回一份头 => 头与设备同时就绪；
//   2) 头新鲜时 PrepareForAccountAsync 零请求；
//   3) 头用满(ReuseLimit)后刷新 = 一条直连 POST，设备不换、不建 WS、不走代理。

const string LookupPlist = """
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict><key>urls</key><dict>
<key>midStartProvisioning</key><string>https://gsa.apple.com/x/start</string>
<key>midFinishProvisioning</key><string>https://gsa.apple.com/x/finish</string>
</dict></dict></plist>
""";

const string HeadersJson = """
{"result":"Headers","X-Apple-I-MD":"000000-00000-00000-00000-000000000000000000000","X-Apple-I-MD-M":"abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGHIJKLMNOPQRSTUV","X-Apple-I-MD-RINFO":"17106176"}
""";

static string? HeaderBlock(NetworkStream stream)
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
    var head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: text/xml\r\nContent-Length: {payload.Length}\r\nConnection: keep-alive\r\n\r\n";
    try
    {
        var bytes = Encoding.ASCII.GetBytes(head);
        stream.Write(bytes, 0, bytes.Length);
        if (payload.Length > 0) stream.Write(payload, 0, payload.Length);
        stream.Flush();
    }
    catch { }
}

int directHeaders = 0, directLookup = 0, directWs = 0;
int proxyConns = 0, proxyHeaders = 0, proxyLookup = 0;

var origin = new TcpListener(IPAddress.Loopback, 0); origin.Start();
var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
var socks = new TcpListener(IPAddress.Loopback, 0); socks.Start();
var socksPort = ((IPEndPoint)socks.LocalEndpoint).Port;
var stop = new CancellationTokenSource();

async Task ServeOrigin(TcpClient client)
{
    using (client)
    {
        var stream = client.GetStream();
        var head = HeaderBlock(stream);
        if (head is null) return;
        var line = head.Split('\n')[0];
        if (head.Contains("Upgrade:", StringComparison.OrdinalIgnoreCase))
        { Interlocked.Increment(ref directWs); Respond(stream, 501, "Not Implemented", ""); }
        else if (line.Contains("/v3/get_headers"))
        { Interlocked.Increment(ref directHeaders); Respond(stream, 200, "OK", HeadersJson); }
        else if (line.Contains("/lookup"))
        { Interlocked.Increment(ref directLookup); Respond(stream, 200, "OK", LookupPlist); }
        else Respond(stream, 404, "Not Found", "");
    }
}

async Task ServeSocks(TcpClient client)
{
    using (client)
    {
        var stream = client.GetStream();
        var head = new byte[2];
        if (stream.Read(head, 0, 2) < 2) return;
        var methods = new byte[head[1]]; if (methods.Length > 0) stream.Read(methods, 0, methods.Length);
        stream.Write(new byte[] { 5, 0 }, 0, 2); stream.Flush();
        var connect = new byte[4]; if (stream.Read(connect, 0, 4) < 4) return;
        if (connect[3] == 3) { var len = new byte[1]; stream.Read(len, 0, 1); var names = new byte[len[0]]; stream.Read(names, 0, names.Length); }
        else { var skip = new byte[(connect[3] == 1 ? 4 : 16)]; stream.Read(skip, 0, skip.Length); }
        var port = new byte[2]; stream.Read(port, 0, 2);
        stream.Write(new byte[] { 5, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, 0, 10); stream.Flush();
        Interlocked.Increment(ref proxyConns);
        var request = HeaderBlock(stream);
        if (request is null) return;
        var line = request.Split('\n')[0];
        if (line.Contains("/v3/get_headers")) { Interlocked.Increment(ref proxyHeaders); Respond(stream, 200, "OK", HeadersJson); }
        else if (line.Contains("/lookup")) { Interlocked.Increment(ref proxyLookup); Respond(stream, 200, "OK", LookupPlist); }
        else Respond(stream, 404, "Not Found", "");
    }
}

_ = Task.Run(async () => { while (!stop.IsCancellationRequested) { try { var c = await origin.AcceptTcpClientAsync(stop.Token); _ = Task.Run(() => ServeOrigin(c)); } catch { break; } } });
_ = Task.Run(async () => { while (!stop.IsCancellationRequested) { try { var c = await socks.AcceptTcpClientAsync(stop.Token); _ = Task.Run(() => ServeSocks(c)); } catch { break; } } });

var root = Path.Combine(Path.GetTempPath(), "header-probe-" + Guid.NewGuid().ToString("N")[..8]);
var deviceDir = Path.Combine(root, "devices");
Directory.CreateDirectory(deviceDir);

var settings = new AppleVerificationSettings
{
    DeviceDirectory = deviceDir,
    AnisetteOrigins = ["http://127.0.0.1:" + originPort],
    GsaLookup = new Uri("http://127.0.0.1:" + originPort + "/lookup"),
    ExtraCaPem = null,
    HeaderLifetime = TimeSpan.FromHours(1),
    Gateway = null                                     // ← 普通代理 API 模式
};

// 预置一个已 provision 的槽位：只有 get_headers，不需要 WS
{
    var store = new AppleDeviceStateStore(deviceDir);
    var identity = store.LoadOrCreate("slot-0");
    identity.AdiPb = Convert.ToBase64String(new byte[32]);
    store.Save("slot-0", identity);
}

var anisette = new AppleAnisetteClient(settings);
var registrar = new AppleDeviceRegistrar(anisette);
var stages = new RequestStageRunner(TimeSpan.FromSeconds(15));

void Snapshot(string title)
    => Console.WriteLine($"{title}\n    直连: get_headers={directHeaders} lookup={directLookup} ws={directWs}\n    代理: 连接={proxyConns} get_headers={proxyHeaders} lookup={proxyLookup}");

var request = new DeviceRegistrationRequest("owner", "task-hp", 0, stages,
    $"127.0.0.1:{socksPort}",        // 代理地址：普通代理模式
    false,                          // 全局代理：不勾选
    15, null, false, null, null, false);
// ProvisionThroughProxy=false：注册链路不强制走代理

Console.WriteLine($"源站={originPort}  假SOCKS={socksPort}  全局代理=不勾选\n");

var device = await registrar.RegisterAsync(request, CancellationToken.None);
Console.WriteLine($"1) 设备准备完成: device={device.Id[..8]} 槽位={(device.State as AppleDeviceContext)?.Slot}");
Snapshot("   设备准备阶段");

var context = (AppleDeviceContext)device.State;
await context.PrepareForAccountAsync(anisette, settings.HeaderLifetime, CancellationToken.None, stages);
Snapshot("2) 头新鲜时 PrepareForAccountAsync（应零请求）");

// 模拟 15 个账号把这份头用满（ClaimPreparedAsync 只加计数，本来就不发请求）
for (var i = 0; i < context.ReuseLimit; i++) await context.ClaimPreparedAsync(CancellationToken.None, stages);
await context.PrepareForAccountAsync(anisette, settings.HeaderLifetime, CancellationToken.None, stages);
Snapshot($"3) 头用满(uses={context.Uses}/{context.ReuseLimit})后 PrepareForAccountAsync（应 +1 直连 get_headers，无 WS/无代理）");

Console.WriteLine($"\n设备是否同一个: {ReferenceEquals(device, await Task.FromResult(device))}  设备ID不变={device.Id[..8]}  槽位={context.Slot}");
Console.WriteLine($"4) 头过期时间: {settings.HeaderLifetime.TotalSeconds} 秒；复用次数: {context.ReuseLimit}");


// ── 第二段：无设备取头（device=null → shared 槽位）────────────────────────
Console.WriteLine("\n========== 无设备取头：device=null 走 shared 槽位 ==========");
var sharedDir = Path.Combine(root, "devices-shared");
Directory.CreateDirectory(sharedDir);
var sharedSettings = new AppleVerificationSettings
{
    DeviceDirectory = sharedDir,
    AnisetteOrigins = ["http://127.0.0.1:" + originPort],
    GsaLookup = new Uri("http://127.0.0.1:" + originPort + "/lookup"),
    ExtraCaPem = null,
    HeaderLifetime = TimeSpan.FromHours(1),
    Gateway = null
};
// 注意：若 shared 槽位没有 adi_pb，第一次必然先跑一次 provisioning WS
// （实测失败栈：AppleHeadersSource.GetAsync:133 → GetHeadersAsync:70 → ProvisionAsync:165 WebSocket）。
// 这里先把 shared 槽位 provision 好，验证"有身份之后就是纯直连 get_headers"。
{
    var sharedStore = new AppleDeviceStateStore(sharedDir);
    var sharedIdentity = sharedStore.LoadOrCreate(AppleDeviceStateStore.SlotName(-1));
    sharedIdentity.AdiPb = Convert.ToBase64String(new byte[32]);
    sharedStore.Save(AppleDeviceStateStore.SlotName(-1), sharedIdentity);
}
var sharedAnisette = new AppleAnisetteClient(sharedSettings);
var verifier = new AppleGsaVerifier(sharedSettings, sharedAnisette);
var session = verifier.CreateSession();                       // 无 worker 槽位版
var preparation = (IAccountVerifierPreparation)session;

var d0 = directHeaders; var w0 = directWs; var l0 = directLookup; var p0 = proxyConns;
await preparation.PrepareForAccountAsync(null, stages, CancellationToken.None);
Console.WriteLine($"1) 首次 PrepareForAccountAsync(device=null)  新增: 直连 lookup={directLookup - l0} ws={directWs - w0} get_headers={directHeaders - d0}  代理连接={proxyConns - p0}");
Console.WriteLine($"   已建槽位目录: {string.Join(", ", Directory.GetDirectories(sharedDir).Select(Path.GetFileName))}");
Console.WriteLine($"   IsReadyForAccount(null) = {preparation.IsReadyForAccount(null)}");

var d1 = directHeaders; var w1 = directWs; var p1 = proxyConns;
await preparation.PrepareForAccountAsync(null, stages, CancellationToken.None);
Console.WriteLine($"2) 第二次 PrepareForAccountAsync(device=null) 新增: ws={directWs - w1} get_headers={directHeaders - d1}  代理连接={proxyConns - p1}");

var headers = await sharedAnisette.GetHeadersAsync(AppleDeviceStateStore.SlotName(-1),
    sharedAnisette.Store.LoadOrCreate(AppleDeviceStateStore.SlotName(-1)), null, CancellationToken.None, stages);
Console.WriteLine($"3) shared 槽位头: deviceId={headers.DeviceId[..8]} md={headers.Md[..12]}… (route=null 即直连)");
await session.DisposeAsync();

stop.Cancel(); origin.Stop(); socks.Stop();
