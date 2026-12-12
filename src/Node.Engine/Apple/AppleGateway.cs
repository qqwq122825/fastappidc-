namespace Node.Engine.Apple;

/// <summary>
/// 一条固定入口 + 账密认证的"轮换网关"（例如 us.udealproxy.com:6666）。
/// 出口 IP 由网关分配：带 session 时同一 session 固定一个 IP，换 session 才换 IP。
/// 账号里绝不写入日志或历史（只出现在 route 的凭据里）。
/// </summary>
public sealed record AppleGatewaySettings(string HostPort, string User, string Password, int SessionMinutes = 30)
{
    /// <summary>解析 `host:port:user:pass` 或 `user:pass@host:port`。</summary>
    public static AppleGatewaySettings? Parse(string? text, int sessionMinutes = 30)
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

    /// <summary>
    /// 账号里如果已经带了 `-session-…-sessTime-…-switch-…`（面板复制出来的那种），先剥掉再拼，
    /// 这样粘贴完整串和粘贴基础账号得到的结果完全一致。
    /// </summary>
    public string BaseUser
    {
        get
        {
            var at = User.IndexOf("-session-", StringComparison.OrdinalIgnoreCase);
            return at <= 0 ? User : User[..at];
        }
    }

    /// <summary>面板里已经写明的 sessTime（分钟）；没写就用默认值。</summary>
    public int EffectiveSessionMinutes
    {
        get
        {
            var at = User.IndexOf("-sessTime-", StringComparison.OrdinalIgnoreCase);
            if (at < 0) return SessionMinutes;
            var rest = User[(at + 9)..];
            var end = rest.IndexOfAny(new[] { '-', '_' });
            var value = end < 0 ? rest : rest[..end];
            return int.TryParse(value, out var minutes) ? Math.Max(SessionMinutes, minutes) : SessionMinutes;
        }
    }

    /// <summary>带会话后缀的账号：同一会话固定出口 IP，换会话即换 IP。</summary>
    public string UserFor(string session) => $"{BaseUser}-session-{session}-sessTime-{EffectiveSessionMinutes}-switch-0";
    /// <summary>不带会话：网关按"每条新连接"轮换出口 IP（受控并发下最省事）。</summary>
    public string UserPerConnection => User;
    /// <summary>粘性会话路由：同一会话固定一个出口 IP，换会话才换 IP。</summary>
    public AppleProxyRoute RouteForSession(string session)
        => AppleProxyRoute.Parse($"socks5://{UserFor(session)}:{Password}@{HostPort}")!;
    /// <summary>按连接轮换（不粘性）：每条新连接一个 IP。</summary>
    public AppleProxyRoute RouteForConnection()
        => AppleProxyRoute.Parse($"socks5://{UserPerConnection}:{Password}@{HostPort}")!;

    /// <summary>用户的 custom 编号（账号里形如 `custom-29776`），用于调用强制换出口的接口。</summary>
    public string? CustomId
    {
        get
        {
            var at = User.IndexOf("custom-", StringComparison.OrdinalIgnoreCase);
            if (at < 0) return null;
            var rest = User[(at + 7)..];
            var end = rest.IndexOfAny(new[] { '-', '_' });
            var value = end < 0 ? rest : rest[..end];
            return value.Length > 0 && value.All(char.IsAsciiDigit) ? value : null;
        }
    }

    /// <summary>供应商的强制换出口接口端口（面板里的 API 端口，默认 7777）。</summary>
    public int UpdatePort { get; init; } = 7777;

    /// <summary>`/update` 强制该会话换出口 IP（实测：调用后同一会话立即换 IP 并保持粘性）。</summary>
    public Uri? UpdateUri(string session)
    {
        if (CustomId is not { } custom) return null;
        var colon = HostPort.LastIndexOf(':');
        if (colon <= 0) return null;
        var uri = $"http://{HostPort[..colon]}:{UpdatePort}/update?custom={custom}&session={Uri.EscapeDataString(session)}&password={Uri.EscapeDataString(Password)}";
        return Uri.TryCreate(uri, UriKind.Absolute, out var parsed) ? parsed : null;
    }
}
