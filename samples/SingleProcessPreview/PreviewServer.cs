using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SingleProcessPreview;

// Deliberately closed schema: the UI has no reference to the production engine, paths or data.
internal sealed record PreviewSnapshot(string State, int? Completed, int? Total, DateTimeOffset UpdatedAt, string Session);

internal static class PreviewState
{
    private static readonly string Session = Convert.ToHexString(RandomNumberGenerator.GetBytes(5));
    private static PreviewSnapshot current = NewSnapshot("idle");
    internal static PreviewSnapshot Current => Volatile.Read(ref current);

    private static PreviewSnapshot NewSnapshot(string state) => state switch
    {
        "sample" => new(state, 42, 120, DateTimeOffset.UtcNow, Session),
        "idle" or "stale" => new(state, null, null, DateTimeOffset.UtcNow, Session),
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    internal static void Set(string state) => Interlocked.Exchange(ref current, NewSnapshot(state));
}

internal sealed partial class PreviewServer : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly byte[] secret = Encoding.ASCII.GetBytes(WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32)));
    private readonly IPAddress address;
    private readonly bool allowExternalPeer;
    private readonly byte[] html;
    private readonly string policy;
    private int stopping;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private string origin = "";
    private string? loopbackOrigin;
    private int listenPort;
    internal string Address => origin + "/";
    internal string Link => origin + "/#" + Encoding.ASCII.GetString(secret);

    internal static bool IsPrivateV4(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var a = ip.GetAddressBytes();
        return a[0] == 10 || (a[0] == 172 && a[1] >= 16 && a[1] <= 31) || (a[0] == 192 && a[1] == 168);
    }

    internal static bool IsShareableV4(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var a = ip.GetAddressBytes();
        return a[0] != 0 && a[0] != 127 && a[0] < 224 && !(a[0] == 169 && a[1] == 254);
    }

    internal static IEnumerable<IPAddress> LocalAddresses() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address).Where(IsShareableV4).Distinct();

    private PreviewServer(IPAddress ip, DashboardForm? dashboard, int port, string password)
    {
        taskHost = dashboard is null ? null : new TaskHost(dashboard, dashboard, dashboard.AcceptWebUpload, dashboard.CaptureExport);
        address = ip;
        allowExternalPeer = !IPAddress.IsLoopback(ip) && password != "mtx123";
        passwordHash = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        using var resource = typeof(PreviewServer).Assembly.GetManifestResourceStream("Preview.index.html")
            ?? throw new InvalidOperationException("Missing embedded page.");
        using var reader = new StreamReader(resource, Encoding.UTF8);
        var page = reader.ReadToEnd().Replace("\r\n", "\n").Replace('\r', '\n');
        html = Encoding.UTF8.GetBytes(page);
        var start = page.IndexOf("<script>", StringComparison.Ordinal);
        var end = page.IndexOf("</script>", StringComparison.Ordinal);
        if (start < 0 || end < start + 8) throw new InvalidOperationException("Missing embedded script.");
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(page[(start + 8)..end])));
        policy = $"default-src 'none'; script-src 'sha256-{hash}'; style-src 'unsafe-inline'; connect-src 'self'; " +
                 "img-src data:; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = Environments.Production
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 128;
            options.Limits.MaxConcurrentConnections = 24;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(8);
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(15);
            options.Listen(ip, port, listen => listen.Protocols = HttpProtocols.Http1);
            if (port != 0 && !IPAddress.IsLoopback(ip))
                options.Listen(IPAddress.Loopback, port, listen => listen.Protocols = HttpProtocols.Http1);
        });
        app = builder.Build();
        app.Run(HandleAsync);
    }

    internal static async Task<PreviewServer> StartAsync(IPAddress address, DashboardForm? dashboard = null, int port = 0, string password = "mtx123")
    {
        using var span = DebugTrace.Measure("web.start");
        try
        {
            if (!address.Equals(IPAddress.Loopback) && (!IsShareableV4(address) || !LocalAddresses().Contains(address)))
                throw new ArgumentException("请选择本机已配置的 IPv4 地址。", nameof(address));
            if ((uint)port > 65535 || !ValidPassword(password)) throw new ArgumentException("端口或访问密码无效。");
            if (!IPAddress.IsLoopback(address) && !IsPrivateV4(address) && password == "mtx123")
                throw new ArgumentException("公网接口必须修改默认访问密码。", nameof(password));
            var server = new PreviewServer(address, dashboard, port, password);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await server.app.StartAsync(deadline.Token).ConfigureAwait(false);
                var endpoint = server.app.Urls.Select(value => new Uri(value)).Single(uri => uri.Host == address.ToString());
                if (!string.Equals(endpoint.Host, address.ToString(), StringComparison.Ordinal) || endpoint.Port <= 0)
                    throw new InvalidOperationException("Unexpected binding.");
                server.origin = endpoint.GetLeftPart(UriPartial.Authority);
                server.listenPort = endpoint.Port;
                if (port != 0 && !IPAddress.IsLoopback(address))
                    server.loopbackOrigin = new Uri($"http://127.0.0.1:{port}").GetLeftPart(UriPartial.Authority);
                return server;
            }
            catch
            {
                // Preserve the bind/initialization failure even if cleanup of a partly
                // started host also fails.
                try { await server.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup) { PreviewLog.App.Record(PreviewEvent.WebError, error: cleanup); }
                throw;
            }
        }
        catch { span.Fail(); throw; }
    }

    private async Task HandleAsync(HttpContext context)
    {
        var r = context.Request;
        var response = context.Response;
        var remote = context.Connection.RemoteIpAddress;
        response.Headers["Cache-Control"] = "no-store, max-age=0";
        response.Headers["Referrer-Policy"] = "same-origin";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Content-Security-Policy"] = policy;
        response.Headers["X-Frame-Options"] = "DENY";
        if (Volatile.Read(ref stopping) != 0 || remote is null ||
            !(IPAddress.IsLoopback(remote) || (!IPAddress.IsLoopback(address) && (IsPrivateV4(remote) || (allowExternalPeer && IsShareableV4(remote))))) ||
            !(string.Equals(RequestOrigin(r), origin, StringComparison.Ordinal) ||
              (IPAddress.IsLoopback(remote) && string.Equals(RequestOrigin(r), loopbackOrigin, StringComparison.Ordinal)) ||
              WebHostPolicy.AllowsPublicAlias(r.Host.Value, listenPort, allowExternalPeer)) ||
            r.QueryString.HasValue)
        { response.StatusCode = 403; return; }

        if (r.Path == "/" && HttpMethods.IsGet(r.Method))
        {
            response.ContentType = "text/html; charset=utf-8";
            using var span = DebugTrace.Measure("web.page.send", html.Length);
            try { await response.Body.WriteAsync(html, context.RequestAborted); }
            catch { span.Fail(); throw; }
            return;
        }
        if (r.Path == "/auth" || r.Path == "/login" || r.Path == "/logout")
        { await SessionApiAsync(context); return; }
        bool change = r.Path == "/view" && HttpMethods.IsPost(r.Method);
        bool task = r.Path.StartsWithSegments("/task");
        if (!change && !task && !((r.Path == "/snapshot" || r.Path == "/simulation" || r.Path == "/capacity") && HttpMethods.IsGet(r.Method)))
        { response.StatusCode = 404; return; }
        if (!Authenticated(r)) { response.StatusCode = 401; return; }
        if (HttpMethods.IsGet(r.Method) && !SafeRead(r)) { response.StatusCode = 403; return; }

        if (task) { await TaskApiAsync(context); return; }
        if (r.Path == "/capacity")
        {
            using var span = DebugTrace.Measure("web.capacity.send");
            await ReplyAsync(context, new { target = 200, limit = 300, ttlSeconds = 60, leadSeconds = 30,
                points = CapacityScenario.Points.Select(CapacityScenario.At).ToArray() }, context.RequestAborted);
            return;
        }
        if (r.Path == "/simulation")
        {
            response.ContentType = "application/json; charset=utf-8";
            using var span = DebugTrace.Measure("web.simulation.send");
            try { await JsonSerializer.SerializeAsync(response.Body, SimulationView.Current, Json, context.RequestAborted); }
            catch { span.Fail(); throw; }
            return;
        }
        if (change)
        {
            if (!SameOrigin(r))
            { response.StatusCode = 403; return; }
            if (!string.Equals(r.ContentType, "application/json", StringComparison.OrdinalIgnoreCase))
            { response.StatusCode = 415; return; }
            if (r.ContentLength is null or <= 0) { response.StatusCode = 400; return; }
            if (r.ContentLength > 128)
            {
                // Do not reuse a connection with an unread, over-limit body.
                response.Headers["Connection"] = "close";
                response.StatusCode = 413;
                return;
            }
            var bytes = new byte[(int)r.ContentLength.Value];
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            budget.CancelAfter(TimeSpan.FromSeconds(4));
            using var span = DebugTrace.Measure("web.view.receive");
            try
            {
                await r.Body.ReadExactlyAsync(bytes, budget.Token);
                using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
                    !root.TryGetProperty("state", out var data) || data.ValueKind != JsonValueKind.String ||
                    data.GetString() is not ("idle" or "sample" or "stale"))
                { response.StatusCode = 400; return; }
                if (Volatile.Read(ref stopping) != 0) { response.StatusCode = 410; return; }
                PreviewState.Set(data.GetString()!);
            }
            catch (JsonException) { span.Fail(); response.StatusCode = 400; return; }
            catch (OperationCanceledException) { span.Fail(); response.StatusCode = 408; return; }
            catch { span.Fail(); throw; }
        }
        response.ContentType = "application/json; charset=utf-8";
        using var send = DebugTrace.Measure("web.snapshot.send");
        try { await JsonSerializer.SerializeAsync(response.Body, PreviewState.Current, Json, context.RequestAborted); }
        catch { send.Fail(); throw; }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0) return;
        controlLifetime.Cancel();
        lock (sessionLock) sessions.Clear();
        using var span = DebugTrace.Measure("web.stop");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            try { await app.StopAsync(deadline.Token).ConfigureAwait(false); }
            finally { await app.DisposeAsync().ConfigureAwait(false); }
        }
        catch { span.Fail(); throw; }
    }
}
