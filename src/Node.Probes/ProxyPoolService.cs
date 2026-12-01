using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Node.Contracts;

namespace Node.Probes;

/// <summary>One user's in-memory proxy pool. Manual, bounded import; never probes/rotates nodes.</summary>
public sealed class ProxyPoolService : IDisposable
{
    private const int MaximumResponseBytes = 262144;
    private readonly object sync = new();
    private readonly List<ProxyPoolNode> nodes = [];
    private readonly SemaphoreSlim importGate = new(1, 1);
    private readonly HttpClient client;
    private string state = "Idle";
    private int workConcurrency, batchRequests;

    public ProxyPoolService(HttpMessageHandler? handler = null)
    {
        handler ??= new SocketsHttpHandler
        {
            // Extraction is a normal provider API request: honor the user's OS network/proxy route.
            // This is independent of the explicit per-node proxy route used for Google and ipify.
            UseProxy = true, AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        client = new HttpClient(handler, true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NodeController/0.1.0");
    }

    public ProxyPoolSnapshot Snapshot() { lock (sync) return new() { Nodes = [.. nodes], State=state, WorkConcurrency=workConcurrency, BatchRequests=batchRequests }; }

    public async Task<ProxyPoolImportResult> ImportAsync(ProxyPoolImportRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ProxyKind is not (ProxyKind.Http or ProxyKind.Socks5))
            throw new ArgumentException("请选择提取节点实际使用的 HTTP 或 SOCKS5 协议。");
        if (request.WorkConcurrency is < 0 or > 8192) throw new ArgumentException("文件工作并发无效。");
        if (request.SourceUrl is null || request.Text is null || request.SourceUrl.Length > 4096 || request.Text.Length > MaximumResponseBytes)
            throw new ArgumentException("导入内容超出上限。");
        var hasUrl = !string.IsNullOrWhiteSpace(request.SourceUrl);
        var hasText = !string.IsNullOrWhiteSpace(request.Text);
        if (hasUrl == hasText) throw new ArgumentException("提取 API 地址与手动节点文本必须二选一。");
        var source = hasUrl ? ValidateSource(request.SourceUrl) : null;
        if (!await importGate.WaitAsync(0, token)) throw new InvalidOperationException("已有一次提取正在进行，请等待完成。");
        try
        {
            lock(sync)
            {
                if(request.ReplaceExisting)nodes.Clear();
                state="Extracting";workConcurrency=request.WorkConcurrency;batchRequests=source is null?0:1;
            }
            var text = request.Text;
            if (source is not null)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    using var message = new HttpRequestMessage(HttpMethod.Get, source);
                    using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                    await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                    var buffer = new byte[MaximumResponseBytes + 1];
                    var total = 0;
                    while (total < buffer.Length)
                    {
                        var read = await stream.ReadAsync(buffer.AsMemory(total), deadline.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        total += read;
                    }
                    if (total > MaximumResponseBytes) return Result("FetchFailed", "提取响应超过 256 KiB，未导入任何节点。");
                    text = Encoding.UTF8.GetString(buffer, 0, total);
                    // Provider whitelist failures may use either HTTP 200 or 403.
                    if (WhitelistIp(text) is { } requiredIp) return Result("WhitelistRequired", "供应商白名单未授权；请在供应商后台确认服务器出口 IP。", requiredIp);
                    if (response.StatusCode != HttpStatusCode.OK) return Result("FetchFailed", "提取接口未返回 HTTP 200；不重试、不跟随重定向。");
                }
                catch (OperationCanceledException) { return Result("FetchFailed", "提取已取消或超时，未自动重试。"); }
                catch (Exception error) when (error is HttpRequestException or IOException or SocketException)
                { return Result("FetchFailed", "提取连接失败，未自动重试；请检查 API 与网络。"); }
            }
            if (WhitelistIp(text) is { } ip) return Result("WhitelistRequired", "供应商白名单未授权；请在供应商后台确认服务器出口 IP。", ip);
            var parsed = new List<ProxyPoolNode>();
            var invalid = 0;
            foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var value = raw.Trim().TrimStart('\uFEFF').TrimEnd('\\').Trim();
                if (value.Length == 0) continue;
                if (TryNode(value, request.ProxyKind, out var node)) parsed.Add(node!); else invalid++;
            }
            lock (sync)
            {
                state=parsed.Count>0?"Ready":"Malformed";
                var keys = nodes.Select(Key).ToHashSet(StringComparer.Ordinal);
                int added = 0, duplicates = 0, skipped = 0;
                foreach (var node in parsed)
                {
                    if (!keys.Add(Key(node))) { duplicates++; continue; }
                    nodes.Add(node); added++;
                }
                return new()
                {
                    Outcome = parsed.Count > 0 ? "Imported" : "Malformed", Added = added, Duplicates = duplicates,
                    InvalidLines = invalid, Skipped = skipped, LimitReached = skipped > 0, Total = nodes.Count,
                    Message = parsed.Count > 0 ? "节点已解析；未执行连通检查。" : "未找到有效 IP:端口，未将错误文本当作节点。",
                    Nodes = [.. nodes], LatestNodes = parsed.DistinctBy(Key).Select(node => node with { }).ToList()
                };
            }
        }
        finally { importGate.Release(); }
    }

    public static Uri ValidateSource(string value)
    {
        // Only the provider requested by the user is enabled. Never embed a real account/query in source.
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.Host != "usapi.udealproxy.com" || uri.Port != 7777 ||
            uri.AbsolutePath != "/iplist" || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("当前提取 API 仅支持已指定供应商的 /iplist 接口；节点地址请用手动导入。");
        return uri;
    }

    private static bool TryNode(string value, ProxyKind kind, out ProxyPoolNode? node)
    {
        node = null;
        var delimiter = value.LastIndexOf(':');
        if (delimiter < 1 || !int.TryParse(value.AsSpan(delimiter + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            return false;
        var host = value[..delimiter].Trim('[', ']');
        if (!IPAddress.TryParse(host, out var ip)) return false;
        // Reject ambiguous shorthand/integer IPv4 not present in provider IP:port output.
        if (ip.AddressFamily == AddressFamily.InterNetwork && host != ip.ToString()) return false;
        var address = ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]:{port}" : $"{ip}:{port}";
        node = new() { Address = address, ProxyKind = kind };
        return true;
    }

    private static string? WhitelistIp(string text)
    {
        if (!text.Contains("白名单", StringComparison.Ordinal) ||
            !(text.Contains("不存在", StringComparison.Ordinal) || text.Contains("未授权", StringComparison.Ordinal) || text.Contains("未添加", StringComparison.Ordinal))) return null;
        var match = Regex.Match(text, @"(?<![0-9])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?![0-9])", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        return match.Success && IPAddress.TryParse(match.Value, out var ip) ? ip.ToString() : "";
    }

    private ProxyPoolImportResult Result(string outcome, string message, string requiredIp = "")
    { lock (sync) { state=outcome;return new() { Outcome = outcome, Message = message, RequiredIp = requiredIp, Total = nodes.Count, Nodes = [.. nodes] }; } }
    private static string Key(ProxyPoolNode node) => ((int)node.ProxyKind).ToString(CultureInfo.InvariantCulture) + ":" + node.Address;

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, token).ConfigureAwait(false);
        foreach (var address in addresses.Where(IsPublic))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); if (token.IsCancellationRequested) throw; }
        }
        throw new HttpRequestException("提取服务没有可连接的公网地址。");
    }

    private static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !(b[0] is 0 or 10 or 127 || b[0] >= 224 || b[0] == 169 && b[1] == 254 ||
                b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] is 0 or 168 ||
                b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] == 198 && b[1] is 18 or 19 ||
                b[0] == 198 && b[1] == 51 && b[2] == 100 || b[0] == 203 && b[1] == 0 && b[2] == 113);
        return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8);
    }

    public void Dispose() { client.Dispose(); importGate.Dispose(); }
}
