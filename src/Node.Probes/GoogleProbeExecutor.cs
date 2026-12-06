using System.Net;
using System.Text;
using System.Text.Json;
using Node.Contracts;
using Node.Engine;

namespace Node.Probes;

/// <summary>Strict TLS, bounded response reads, zero retries, and no route fallback.</summary>
public sealed class GoogleProbeExecutor : IWorkExecutor, IExitIpReader
{
    private readonly HttpClient client;
    private readonly TimeSpan timeout;
    private readonly int retryCount;

    public GoogleProbeExecutor(ProbeRequest request, HttpMessageHandler? handler = null)
    {
        RunCoordinator.Validate(request);
        var proxyUri = ValidateProxy(request);
        timeout = TimeSpan.FromSeconds(request.TimeoutSeconds);
        retryCount = request.RetryCount;
        if (handler is null)
        {
            var sockets = new SocketsHttpHandler
            {
                UseProxy = proxyUri is not null, AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = timeout,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = int.MaxValue
            };
            if (proxyUri is not null)
            {
                sockets.Proxy = new WebProxy(proxyUri)
                {
                    Credentials = string.IsNullOrEmpty(request.Username) ? null :
                        new NetworkCredential(request.Username, request.Password)
                };
            }
            handler = sockets;
        }
        client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("NodeController/0.1.0");
    }

    public static Uri? ValidateProxy(ProbeRequest request)
    {
        if (request.ProxyKind == ProxyKind.Direct)
        {
            if (!string.IsNullOrWhiteSpace(request.ProxyAddress) || !string.IsNullOrEmpty(request.Username) || !string.IsNullOrEmpty(request.Password))
                throw new ArgumentException("Direct mode cannot contain proxy fields.");
            return null;
        }
        if (request.ProxyKind is not ProxyKind.Http and not ProxyKind.Socks5) throw new ArgumentException("Unsupported proxy kind.");
        var value = request.ProxyAddress.Trim();
        var scheme = request.ProxyKind == ProxyKind.Http ? "http" : "socks5";
        if (!value.Contains("://", StringComparison.Ordinal)) value = scheme + "://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != scheme ||
            string.IsNullOrEmpty(uri.Host) || uri.Port is < 1 or > 65535 ||
            !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Proxy must be host:port (or selected-scheme://host:port), without URL credentials, path, query or fragment.");
        // SOCKS has no default port; HTTP may use its standard port 80.
        if (scheme == "socks5" && uri.Port == -1) throw new ArgumentException("SOCKS5 proxy requires an explicit port.");
        if (string.IsNullOrEmpty(request.Username) && !string.IsNullOrEmpty(request.Password))
            throw new ArgumentException("A proxy password requires a username.");
        return uri;
    }

    public async Task<WorkExecutionResult> ExecuteAsync(int index, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = (await ExecuteOnceAsync(index, cancellationToken).ConfigureAwait(false)) with { GoogleAttempts = attempt };
            // Never retry challenges, 403/429, cancellation, redirects or other non-transient HTTP failures.
            var retryable = result.Outcome == "Failed" && (result.StatusCode is null or 408 or >= 500);
            if (!retryable || attempt > retryCount || cancellationToken.IsCancellationRequested) return result;
            try { await Task.Delay(150, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return result with { Outcome = "Cancelled", Error = "等待重试时已取消。" }; }
        }
    }

    private async Task<WorkExecutionResult> ExecuteOnceAsync(int index, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.google.com/");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            var body = await ReadSampleAsync(response, 65_536, deadline.Token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            var challenge = body.Contains("/sorry/", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("unusual traffic", StringComparison.OrdinalIgnoreCase) ||
                body.Contains("recaptcha", StringComparison.OrdinalIgnoreCase);
            if (status is 403 or 429 || challenge)
                return new() { Outcome = "EnvironmentLimited", StatusCode = status, Error = "Upstream rejected or challenged this request; no automatic retry." };
            return new() { Outcome = status == 200 ? "Success" : "Failed", StatusCode = status,
                Error = status == 200 ? "" : $"Google 返回 HTTP {status}；不跟随重定向。" };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { return new() { Outcome = "Cancelled", Error = "Google 检查已取消。" }; }
        catch (OperationCanceledException)
        { return new() { Outcome = "Failed", Error = $"Google 检查超时（单次预算 {timeout.TotalSeconds:0} 秒）；未直连。" }; }
        catch (HttpRequestException error)
        { return new() { Outcome = "Failed", Error = "Google 检查失败：" + DescribeFailure(error) + "；未直连。" }; }
        catch (IOException error)
        { return new() { Outcome = "Failed", Error = "Google 响应读取失败：" + DescribeFailure(error) + "；未直连。" }; }
    }

    public static string DescribeFailure(Exception error) => error switch
    {
        OperationCanceledException => "请求超时",
        HttpRequestException { StatusCode: { } status } => $"HTTP 响应异常 [{(int)status}]",
        HttpRequestException request => request.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => "DNS 解析失败 [NameResolutionError]",
            HttpRequestError.ConnectionError => "代理/目标连接失败 [ConnectionError]",
            HttpRequestError.SecureConnectionError => "目标 TLS 握手失败 [SecureConnectionError]",
            HttpRequestError.ProxyTunnelError => "代理隧道或 SOCKS5 协商失败 [ProxyTunnelError]",
            HttpRequestError.UserAuthenticationError => "代理认证失败 [UserAuthenticationError]",
            _ => $"网络请求失败 [{request.HttpRequestError}]"
        },
        JsonException or InvalidDataException => "出口服务响应格式无效",
        IOException => "连接中断或响应读取失败",
        _ => "请求未完成"
    };

    public async Task<string> ReadExitIpAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.ipify.org?format=json");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("Exit IP service did not return HTTP 200.", null, response.StatusCode);
        var body = await ReadSampleAsync(response, 4096, deadline.Token).ConfigureAwait(false);
        using var parsed = JsonDocument.Parse(body);
        var value = parsed.RootElement.GetProperty("ip").GetString();
        if (!IPAddress.TryParse(value, out var address)) throw new InvalidDataException("Exit service returned an invalid IP address.");
        return address.ToString();
    }

    private static async Task<string> ReadSampleAsync(HttpResponseMessage response, int maximum, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[maximum];
        var total = 0;
        while (total < maximum)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(total, maximum - total), token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return Encoding.UTF8.GetString(bytes, 0, total);
    }

    public void Dispose() => client.Dispose();
}
