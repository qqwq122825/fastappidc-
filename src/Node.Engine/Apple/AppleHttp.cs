using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Node.Engine.Apple;

/// <summary>Explicit proxy route for one Apple request. No system proxy inheritance:
/// a dead local proxy port must fail visibly instead of being silently bypassed.</summary>
public sealed record AppleProxyRoute(Uri Uri, NetworkCredential? Credential)
{
    public static AppleProxyRoute? Parse(string? address, string? username = null, string? password = null)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        var value = address.Trim();
        if (!value.Contains("://", StringComparison.Ordinal)) value = "socks5://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) throw new ArgumentException("代理地址无效。", nameof(address));
        if (uri.Scheme is not ("socks5" or "socks4" or "http" or "https")) throw new ArgumentException("代理协议仅支持 socks5/http。", nameof(address));
        string? user = username, secret = password;
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var parts = uri.UserInfo.Split(':', 2);
            user = Uri.UnescapeDataString(parts[0]);
            secret = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : secret;
            uri = new UriBuilder(uri) { UserName = "", Password = "" }.Uri;
        }
        var credential = string.IsNullOrEmpty(user) ? null : new NetworkCredential(user, secret ?? "");
        return new AppleProxyRoute(uri, credential);
    }
}

public static class AppleHttp
{
    public static readonly TimeSpan MaximumConnectTimeout=TimeSpan.FromSeconds(10);
    public static TimeSpan ConnectTimeout(TimeSpan configured)
        =>configured<=TimeSpan.Zero?throw new ArgumentOutOfRangeException(nameof(configured)):configured>MaximumConnectTimeout?MaximumConnectTimeout:configured;

    public static HttpClient Create(AppleProxyRoute? route, string? extraCaPem, TimeSpan connectTimeout, string? userAgent = null)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = route is not null,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = ConnectTimeout(connectTimeout),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = int.MaxValue,
            UseCookies = false
        };
        if (route is not null)
            handler.Proxy = new WebProxy(route.Uri) { Credentials = route.Credential };
        if (!string.IsNullOrEmpty(extraCaPem)) handler.SslOptions = new SslClientAuthenticationOptions
        {
            RemoteCertificateValidationCallback = (_, certificate, chain, errors) => Validate(certificate, chain, errors, extraCaPem)
        };
        var client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        if (!string.IsNullOrEmpty(userAgent)) client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        return client;
    }

    /// <summary>Host trust store stays authoritative; the configured PEM only adds a root.</summary>
    private static bool Validate(X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors, string pem)
    {
        if (certificate is null) return false;
        if (errors == SslPolicyErrors.None) return true;
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) return false; // never ignore hostname mismatch
        try
        {
            using var extra = X509Certificate2.CreateFromPem(pem);
            using var custom = new X509Chain();
            custom.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            custom.ChainPolicy.CustomTrustStore.Add(extra);
            custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            custom.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            if (chain is not null)
                foreach (var element in chain.ChainElements)
                    if (!string.Equals(element.Certificate.Thumbprint, extra.Thumbprint, StringComparison.OrdinalIgnoreCase))
                        custom.ChainPolicy.ExtraStore.Add(element.Certificate);
            return custom.Build(new X509Certificate2(certificate));
        }
        catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or ArgumentException)
        { return false; }
    }

    public static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int maximum, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[Math.Min(maximum, 65536)];
        using var output = new MemoryStream(4096);
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maximum) throw new InvalidDataException("响应超出上限。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }
}
