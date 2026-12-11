using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Node.Engine.Verification;

namespace Node.Engine.Apple;

/// <summary>Apple response to one public verdict. Mirrors the shipped FastCheck table:
/// only an explicit Apple answer may become a business verdict.</summary>
public static class AppleVerdict
{
    public const string SecurityLock = "SECURITY_LOCK";
    public const string TryAgainCode = "APPLE_TRY_AGAIN";
    public const string TryAgainReason = "This action could not be completed. Try again.";
    public const string ActionUnavailableCode = "APPLE_ACTION_UNAVAILABLE";
    public const string ActionUnavailableReason = "Apple 暂时无法完成操作，按当前超时重试配置重新验证。";
    public const long TransientRetryEc = -332000;
    public const string TransientRetryCode = "EC:-332000";
    public const long RequestNotCompletedRetryEc = -22404;
    public const string RequestNotCompletedRetryCode = "EC:-22404";
    public const long CannotCompleteRetryEc = -22405;
    public const string CannotCompleteRetryCode = "EC:-22405";
    // A generic EC:-1 means Apple did not process the request at all (usually an
    // already-flagged exit/device), never a password or account conclusion.
    public const long CannotProcessRetryEc = -1;
    public const string CannotProcessRetryCode = "EC:-1";

    public static bool IsRetryCode(string? code)
        => code is TryAgainCode or TransientRetryCode or CannotCompleteRetryCode or RequestNotCompletedRetryCode or ActionUnavailableCode or CannotProcessRetryCode;

    public static (AccountOutcome Outcome, string Code, string Detail) Classify(long? ec, string? message)
    {
        var em = Normalize(message);
        if (em.Contains("this action could not be completed", StringComparison.Ordinal) && em.Contains("try again", StringComparison.Ordinal))
            return (AccountOutcome.Timeout, TryAgainCode, TryAgainReason);
        if (em.Contains("this action cannot be completed at this time", StringComparison.Ordinal))
            return (AccountOutcome.Timeout, ActionUnavailableCode, ActionUnavailableReason);
        if (ec is null) return (AccountOutcome.Other, "EC_MISSING", "返回缺少 Apple 业务码，无法判定。");
        if (ec == 0) return (AccountOutcome.PasswordCorrect, "EC:0", "");
        if (ec == TransientRetryEc)
            return (AccountOutcome.Timeout, TransientRetryCode, "Apple 临时未完成请求（EC:-332000），按当前重试配置重新验证。");
        if (ec == RequestNotCompletedRetryEc)
            return (AccountOutcome.Timeout, RequestNotCompletedRetryCode, "Apple 请求未能完成（EC:-22404），按当前超时重试配置重新验证。");
        if (ec == CannotCompleteRetryEc)
            return (AccountOutcome.Timeout, CannotCompleteRetryCode, "Apple 返回 This Action Cannot Be Completed（EC:-22405），按当前重试配置重新验证。");
        if (em.Contains("the account does not exist", StringComparison.Ordinal)) return (AccountOutcome.NotExists, Code(ec), Text(message));
        if (em.Contains("your account information was entered incorrectly", StringComparison.Ordinal)) return (AccountOutcome.NotExists, Code(ec), Text(message));
        if (em.Contains("password was entered incorrectly", StringComparison.Ordinal) ||
            em.Contains("enter the correct password for this apple account", StringComparison.Ordinal) ||
            em.Contains("incorrect username or password", StringComparison.Ordinal) ||
            em.Contains("username or password is incorrect", StringComparison.Ordinal))
            return (AccountOutcome.PasswordIncorrect, Code(ec), Text(message));
        if (em.Contains("not active", StringComparison.Ordinal)) return (AccountOutcome.NotActivated, Code(ec), Text(message));
        if (em.Contains("request access", StringComparison.Ordinal) || em.Contains("locked for security reasons", StringComparison.Ordinal))
            return (AccountOutcome.Locked, SecurityLock, Text(message));
        if (em.Contains("account is disabled", StringComparison.Ordinal) || em.Contains("account is locked", StringComparison.Ordinal) ||
            em.Contains("has been locked", StringComparison.Ordinal) || em.Contains("has been disabled", StringComparison.Ordinal) ||
            em.Contains("accountdisabled", StringComparison.Ordinal))
            return (AccountOutcome.Locked, Code(ec), Text(message));
        // Explicit account verdicts stay above. EC:-1 is a "not processed" answer, so it
        // retries on the next attempt/route instead of becoming an unretryable Other row.
        if (ec == CannotProcessRetryEc)
            return (AccountOutcome.Timeout, CannotProcessRetryCode, "Apple 暂时无法处理请求（EC:-1），按当前重试配置重新验证。");
        return (AccountOutcome.Other, Code(ec), $"ec={ec} {Text(message)}".Trim());
    }

    /// <summary>Transport/HTTP failures are never password conclusions.</summary>
    public static (AccountOutcome Outcome, string Code, string Detail) FromTransport(Exception error)
    {
        var kind = KindOf(error);
        return kind switch
        {
            "proxy_auth" => (AccountOutcome.Timeout, "NET_PROXY_AUTH", "HTTP 407（代理认证失败），未获得 Apple 业务结论。"),
            "ratelimit" => (AccountOutcome.Timeout, "NET_RATELIMIT", "HTTP 429（请求过多被限流），未获得 Apple 业务结论。"),
            "endpoint" => (AccountOutcome.Timeout, "NET_ENDPOINT", "接口未接受请求（HTTP 404/501：注入标识无效或出口被拦）。"),
            "server" => (AccountOutcome.Timeout, "NET_SERVER", "Apple 服务或出口暂不可用（HTTP 5xx），未获得业务结论。"),
            "tls" => (AccountOutcome.Timeout, "NET_TLS", "TLS 握手或证书校验失败（检查代理是否截断 TLS）。"),
            "proxy" => (AccountOutcome.Timeout, "NET_PROXY", "代理链路异常，未获得 Apple 业务结论。"),
            "network" => (AccountOutcome.Timeout, "NET_NETWORK", "代理或网络链路异常，未获得 Apple 业务结论。"),
            "timeout" => (AccountOutcome.Timeout, "NET_TIMEOUT", "网络超时，未获得 Apple 业务结论。"),
            _ => (AccountOutcome.Other, "NET_" + kind.ToUpperInvariant(), "请求未完成：" + error.GetType().Name)
        };
    }

    public static string KindOf(Exception error)
    {
        if (error is HttpRequestException { StatusCode: { } status })
        {
            var code = (int)status;
            if (code == 407) return "proxy_auth";
            if (code == 429) return "ratelimit";
            if (code is 404 or 501) return "endpoint";
            if (code >= 500) return "server";
            return "http";
        }
        switch (error)
        {
            case RequestStageTimeoutException: return "timeout";
            case OperationCanceledException: return "timeout";
            case SocketException socket when socket.SocketErrorCode == SocketError.TimedOut: return "timeout";
            case SocketException: return "network";
            case System.Security.Authentication.AuthenticationException: return "tls";
            case HttpRequestException request when request.HttpRequestError is HttpRequestError.SecureConnectionError: return "tls";
            case HttpRequestException request when request.HttpRequestError is HttpRequestError.ProxyTunnelError or HttpRequestError.UserAuthenticationError: return "proxy";
            case HttpRequestException: return "network";
            case IOException: return "network";
            default: return "protocol";
        }
    }

    public static string Text(string? value, int limit = 300)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(Math.Min(value.Length, limit));
        foreach (var ch in value)
        {
            if (sb.Length >= limit) break;
            sb.Append(char.IsControl(ch) ? ' ' : ch);
        }
        return sb.ToString().Trim();
    }

    private static string Normalize(string? message)
    {
        if (string.IsNullOrEmpty(message)) return "";
        var normalized = message.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        return string.Join(' ', normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string Code(long? ec) => "EC:" + (ec?.ToString(CultureInfo.InvariantCulture) ?? "?");
}
