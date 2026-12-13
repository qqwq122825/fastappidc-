using System.Net;
using System.Net.Sockets;
using System.Text;
using Node.Engine.Apple;
using Node.Engine.Verification;

// ── 探针 v2 ────────────────────────────────────────────────────────────────
// 目的：实测"全局代理复选框不勾选"时，设备注册链路的三个部分分别走哪里：
//   1) 注册 HTTP（lookup / start / finish，可能经 Worker 的 Transport）
//   2) 注册 WebSocket（/v3/provisioning_session）
//   3) 公共头 get_headers
// 观测手段：
//   ORIGIN 直连服务器（127.0.0.1:OP）：如果请求直接到达这里 = 直连。
//   SOCKS5 假网关（127.0.0.1:SP）  ：握手后会冒充目标回话；请求到达这里 = 走代理。
// 两边各记录 lookup / ws 命中，最后对比即可得出结论。

const string LookupPlist = """
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict><key>urls</key><dict>
<key>midStartProvisioning</key><string>https://gsa.apple.com/x/start</string>
<key>midFinishProvisioning</key><string>https://gsa.apple.com/x/finish</string>
</dict></dict></plist>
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
        if (n >= 4 && buffer[n - 4] == (byte)'\r' && buffer[n - 3] == (byte)'\n' && buffer[n - 2] == (byte)'\r' && buffer[n - 1] == (byte)'\n')
            return Encoding.ASCII.GetString(buffer.ToArray());
    }
    return null;
}

static void Respond(NetworkStream stream, int code, string reason, string? body)
{
    var payload = body is null ? [] : Encoding.UTF8.GetBytes(body);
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

// 直连源站：既当注入服务器，也当 WebSocket 端点
var origin = new TcpListener(IPAddress.Loopback, 0); origin.Start();
var originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
int directLookup = 0, directWs = 0, directHeaders = 0;

// 假 SOCKS5 网关：握手成功后冒充目标回话
var socks = new TcpListener(IPAddress.Loopback, 0); socks.Start();
var socksPort = ((IPEndPoint)socks.LocalEndpoint).Port;
int proxyConnects = 0, proxyLookup = 0, proxyWs = 0, proxyHeaders = 0;

var stop = new CancellationTokenSource();

async Task ServeOrigin(TcpClient client)
{
    using (client)
    {
        var stream = client.GetStream();
        var head = HeaderBlock(stream);
        if (head is null) return;
        var first = head.Split('\n')[0];
        if (head.Contains("Upgrade:", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref directWs);
            Respond(stream, 501, "Not Implemented", null);
        }
        else if (first.Contains("/lookup"))
        {
            Interlocked.Increment(ref directLookup);
            Respond(stream, 200, "OK", LookupPlist);
        }
        else if (first.Contains("/v3/get_headers"))
        {
            Interlocked.Increment(ref directHeaders);
            Respond(stream, 501, "Not Implemented", null);
        }
        else Respond(stream, 404, "Not Found", null);
    }
}

async Task ServeSocks(TcpClient client)
{
    using (client)
    {
        var stream = client.GetStream();
        var head = new byte[2];
        if (stream.Read(head, 0, 2) < 2 || head[0] != 0x05) return;
        var methods = new byte[head[1]];
        if (methods.Length > 0) stream.Read(methods, 0, methods.Length);
        var greeting = new byte[] { 0x05, 0x00 }; // NO AUTH
        stream.Write(greeting, 0, 2); stream.Flush();
        var connect = new byte[4];
        if (stream.Read(connect, 0, 4) < 4 || connect[0] != 0x05) return;
        var atyp = connect[3];
        var skip = atyp switch { 0x01 => 4, 0x04 => 16, 0x03 => (stream.Read(new byte[1], 0, 1) == 1 ? 0 : 0), _ => 0 };
        if (atyp == 0x03)
        {
            var len = new byte[1];
            stream.Read(len, 0, 1);
            skip = len[0];
        }
        var rest = new byte[skip + 2];
        stream.Read(rest, 0, rest.Length);
        var ok = new byte[] { 0x05, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0 };
        stream.Write(ok, 0, ok.Length); stream.Flush();
        Interlocked.Increment(ref proxyConnects);
        var request = HeaderBlock(stream);
        if (request is null) return;
        var line = request.Split('\n')[0];
        if (request.Contains("Upgrade:", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref proxyWs);
            Respond(stream, 501, "Not Implemented", null);
        }
        else if (line.Contains("/lookup"))
        {
            Interlocked.Increment(ref proxyLookup);
            Respond(stream, 200, "OK", LookupPlist);
        }
        else if (line.Contains("/v3/get_headers"))
        {
            Interlocked.Increment(ref proxyHeaders);
            Respond(stream, 501, "Not Implemented", null);
        }
        else Respond(stream, 404, "Not Found", null);
    }
}

_ = Task.Run(async () => { while (!stop.IsCancellationRequested) { try { var c = await origin.AcceptTcpClientAsync(stop.Token); _ = Task.Run(() => ServeOrigin(c)); } catch { break; } } });
_ = Task.Run(async () => { while (!stop.IsCancellationRequested) { try { var c = await socks.AcceptTcpClientAsync(stop.Token); _ = Task.Run(() => ServeSocks(c)); } catch { break; } } });

var root = Path.Combine(Path.GetTempPath(), "route-probe2-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);

async Task<string> Run(string name, bool gatewayMode, bool publicHeadersThroughProxy, bool withTransport, bool preProvisioned = false)
{
    int l0 = directLookup, w0 = directWs, c0 = proxyConnects, pl = proxyLookup, pw = proxyWs, h0 = directHeaders, ph = proxyHeaders;
    var settings = new AppleVerificationSettings
    {
        DeviceDirectory = Path.Combine(root, name.Replace(' ', '_')),
        AnisetteOrigins = ["http://127.0.0.1:" + originPort],
        GsaLookup = new Uri("http://127.0.0.1:" + originPort + "/lookup"),
        ExtraCaPem = null,
        Gateway = gatewayMode ? AppleGatewaySettings.Parse($"127.0.0.1:{socksPort}:gwuser:gwpass") : null
    };
    Directory.CreateDirectory(settings.DeviceDirectory);
    if (preProvisioned) PreProvision(settings.DeviceDirectory);
    var anisette = new AppleAnisetteClient(settings);
    var registrar = new AppleDeviceRegistrar(anisette);
    var transport = withTransport ? new WorkerTransport(settings.Gateway) : null;
    var request = new DeviceRegistrationRequest("owner", "task-" + name.GetHashCode().ToString("x"), 1, null,
        $"127.0.0.1:{socksPort}", publicHeadersThroughProxy, 15, null, false, null, transport, gatewayMode);
    string outcome;
    try { outcome = "OK " + (await registrar.RegisterAsync(request, CancellationToken.None)).Id; }
    catch (Exception error) { outcome = error.GetType().Name + ": " + error.Message.ToString().Split('\n')[0]; }
    await Task.Delay(200);
    return $"""
{name}
    直连源站: lookup={directLookup - l0} ws={directWs - w0} get_headers={directHeaders - h0}
    代理网关: 连接={proxyConnects - c0} lookup={proxyLookup - pl} ws={proxyWs - pw} get_headers={proxyHeaders - ph}
    Transport.Apple 调用={transport?.AppleCalls.Count ?? 0} Transport.Anisette 调用={transport?.AnisetteCalls.Count ?? 0}
    结果: {outcome}
""";
}

void PreProvision(string deviceDir)
{
    // 预置一个已 provision 的槽位（identity + profile + adi_pb）：注册流程会跳过 provisioning，
    // 直接走到 get_headers，这样就能单独观测"公共头"走直连还是走代理。
    var store = new AppleDeviceStateStore(deviceDir);
    var identity = store.LoadOrCreate("slot-0");
    identity.AdiPb = Convert.ToBase64String(new byte[32]);
    store.Save("slot-0", identity);
}

Console.WriteLine($"直连源站端口={originPort}  假SOCKS网关端口={socksPort}");
Console.WriteLine(await Run("A 网关模式 + 不勾选 + 无Transport（PrepareDevice/换设备路径）", true, false, false));
Console.WriteLine(await Run("B 网关模式 + 不勾选 + 有Transport（EnsureDeviceForRow 路径）", true, false, true));
Console.WriteLine(await Run("C 网关模式 + 勾选 + 有Transport（对照）", true, true, true));
Console.WriteLine(await Run("D 普通代理模式 + 不勾选 + 有Transport", false, false, true));
Console.WriteLine(await Run("E 普通代理模式 + 勾选 + 无Transport（对照）", false, true, false));
Console.WriteLine(await Run("F 网关模式 + 不勾选 + 已provision（公共头路径）", true, false, true, preProvisioned: true));
Console.WriteLine(await Run("G 网关模式 + 勾选 + 已provision（公共头对照）", true, true, true, preProvisioned: true));
Console.WriteLine(await Run("H 普通代理模式 + 不勾选 + 已provision（公共头）", false, false, true, preProvisioned: true));
stop.Cancel(); origin.Stop(); socks.Stop();
