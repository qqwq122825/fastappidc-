namespace Node.Engine.Apple;

/// <summary>
/// 一条固定入口 + 账密认证的"轮换网关"（例如 us.udealproxy.com:6666）。
/// 出口 IP 由网关分配：带 session 时同一 session 固定一个 IP，换 session 才换 IP。
/// 账号里绝不写入日志或历史（只出现在 route 的凭据里）。
/// </summary>
public sealed record AppleGatewaySettings(string HostPort, string User, string Password, int SessionMinutes = 5)
{
    /// <summary>解析 `host:port:user:pass` 或 `user:pass@host:port`。</summary>
    public static AppleGatewaySettings? Parse(string? text, int sessionMinutes = 5)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = text.Trim();
        var at = value.LastIndexOf('@');
        string hostPort, user, pass;
        if (at > 0)
        {
            var cred = value[..at]; hostPort = value[(at + 1)..];
            var colon = cred.IndexOf(':');
            if (colon <= 0) return null;
            user = cred[..colon]; pass = cred[(colon + 1)..];
        }
        else
        {
            var parts = value.Split(':');
            if (parts.Length < 3) return null;
            pass = parts[^1]; user = parts[^2]; hostPort = string.Join(':', parts[..^2]);
        }
        if (hostPort.Length == 0 || user.Length == 0) return null;
        return new AppleGatewaySettings(hostPort, user, pass, Math.Clamp(sessionMinutes, 1, 360));
    }

    /// <summary>该地址是否就是本网关。</summary>
    public bool Matches(string? address)
        => !string.IsNullOrWhiteSpace(address) &&
           string.Equals(address.Trim(), HostPort, StringComparison.OrdinalIgnoreCase);

    /// <summary>带会话后缀的账号：同一会话固定出口 IP，换会话即换 IP。</summary>
    public string UserFor(string session) => $"{User}-session-{session}-sessTime-{SessionMinutes}-switch-0";
    /// <summary>不带会话：网关按"每条新连接"轮换出口 IP（受控并发下最省事）。</summary>
    public string UserPerConnection => User;
    /// <summary>粘性会话路由：同一会话固定一个出口 IP，换会话才换 IP。</summary>
    public AppleProxyRoute RouteForSession(string session)
        => AppleProxyRoute.Parse($"socks5://{UserFor(session)}:{Password}@{HostPort}")!;
    /// <summary>按连接轮换（不粘性）：每条新连接一个 IP。</summary>
    public AppleProxyRoute RouteForConnection()
        => AppleProxyRoute.Parse($"socks5://{UserPerConnection}:{Password}@{HostPort}")!;
}
