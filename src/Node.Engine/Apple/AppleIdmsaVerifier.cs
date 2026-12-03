using System.Net;
using System.Text;
using System.Text.Json;
using Node.Engine.Verification;

namespace Node.Engine.Apple;

/// <summary>IDMSA (web) secondary review: its own SRP handshake, its own cookie session,
/// per-request stage budgets, and no reusable login session afterwards.
/// Only an explicit Apple answer may override the GSA verdict.</summary>
public sealed class AppleIdmsaVerifier(AppleVerificationSettings settings) : IWebReviewVerifier
{
    // Public iCloud web client identifier, not an account secret.
    private const string WidgetKey = "d39ba9916b7251055b22c7f910e2ea796ee65e98b2ddecea8f5dde8d9d1a815d";
    private const int MaximumBody = 8192;

    public async Task<WebReviewResult> ReviewAsync(WebReviewRequest request, CancellationToken token)
    {
        var stages = request.Stages ?? new RequestStageRunner(TimeSpan.FromSeconds(20));
        AccountCredentials credentials;
        try
        {
            credentials = await stages.RunAsync("Web复核/读取账号", ct => request.Record.ReadCredentialsAsync(ct).AsTask(), token).ConfigureAwait(false);
        }
        catch (RequestStageTimeoutException) { throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return new WebReviewResult(WebReviewOutcome.Failed, "Web复核读取账号失败。"); }

        var route = AppleProxyRoute.Parse(request.ProxyAddress);
        var cookies = new CookieContainer();
        using var handler = new SocketsHttpHandler
        {
            UseProxy = route is not null,
            Proxy = route is null ? null : new WebProxy(route.Uri) { Credentials = route.Credential },
            AllowAutoRedirect = false,
            CookieContainer = cookies,
            UseCookies = true,
            ConnectTimeout = AppleHttp.MaximumConnectTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        var srp = new AppleSrpClient(credentials.Account, credentials.Password, paddedPublicKey: true);

        int initStatus;
        string initBody;
        Dictionary<string, string> initHeaders;
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
            {
                ["accountName"] = credentials.Account,
                ["a"] = Convert.ToBase64String(srp.PublicKey),
                ["protocols"] = new[] { AppleSrpClient.ProtocolS2k, AppleSrpClient.ProtocolS2kFo }
            });
            (initStatus, initBody, initHeaders) = await stages.RunAsync("Web复核/init",
                ct => PostAsync(client, settings.IdmsaInit, payload, null, ct), token).ConfigureAwait(false);
        }
        catch (RequestStageTimeoutException) { throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { return Transport(error, "init"); }

        var session = SessionHeaders(initHeaders);
        if (initStatus == 0) return new WebReviewResult(WebReviewOutcome.Failed, "Web复核 init 无响应。");
        using (var document = Parse(initBody))
        {
            var errors = ServiceErrors(document);
            if (initStatus != 200 || errors.Count > 0)
            {
                var evaluated = Evaluate(initStatus, document, "init");
                // init never submitted a password proof, so it cannot conclude anything about the password.
                return evaluated.Verdict is not null ? new WebReviewResult(WebReviewOutcome.Failed, "Web复核 init 未完成，尚未校验密码。") : evaluated;
            }
            var challenge = Challenge(document.RootElement);
            if (challenge.Error.Length > 0) return new WebReviewResult(WebReviewOutcome.Failed, challenge.Error);
            try
            {
                var salt = Convert.FromBase64String(challenge.Salt);
                var serverPublic = Convert.FromBase64String(challenge.Public);
                if (salt.Length is 0 or > 1024 || serverPublic.Length is 0 or > AppleSrpClient.PublicKeyBytes)
                    return new WebReviewResult(WebReviewOutcome.Failed, "Web复核 init 返回异常的 SRP 挑战长度。");
                srp.ComputeProof(salt, serverPublic, challenge.Iterations, challenge.Protocol);
            }
            catch (Exception error) when (error is FormatException or InvalidDataException or ArgumentException)
            { return new WebReviewResult(WebReviewOutcome.Failed, "Web复核 SRP 计算失败。"); }

            var completePayload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
            {
                ["accountName"] = credentials.Account,
                ["m1"] = Convert.ToBase64String(srp.M1),
                ["m2"] = Convert.ToBase64String(srp.ExpectedServerProof),
                ["c"] = challenge.Challenge,
                ["rememberMe"] = true,
                ["trustTokens"] = Array.Empty<string>()
            });
            int completeStatus;
            string completeBody;
            try
            {
                (completeStatus, completeBody, _) = await stages.RunAsync("Web复核/complete",
                    ct => PostAsync(client, settings.IdmsaComplete, completePayload, session, ct), token).ConfigureAwait(false);
            }
            catch (RequestStageTimeoutException) { throw; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { return Transport(error, "complete"); }
            using var final = Parse(completeBody);
            return Evaluate(completeStatus, final, "complete");
        }
    }

    private static (string Salt, string Public, int Iterations, string Protocol, string Challenge, string Error) Challenge(JsonElement root)
    {
        string? Field(string name) => root.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        } : null;
        var salt = Field("salt"); var serverPublic = Field("b"); var challenge = Field("c");
        var protocol = Field("protocol");
        var iterationsRaw = root.TryGetProperty("iteration", out var iteration) && iteration.ValueKind == JsonValueKind.Number ? iteration.GetInt32() : (int?)null;
        if (string.IsNullOrEmpty(salt) || string.IsNullOrEmpty(serverPublic) || string.IsNullOrEmpty(challenge) ||
            string.IsNullOrEmpty(protocol) || iterationsRaw is null)
            return ("", "", 0, "", "", "Web复核 init 缺少 SRP 挑战字段。");
        if (protocol is not (AppleSrpClient.ProtocolS2k or AppleSrpClient.ProtocolS2kFo))
            return ("", "", 0, "", "", "Web复核 init 返回不支持的 SRP 协议。");
        if (iterationsRaw is < 1 or > 1_000_000) return ("", "", 0, "", "", "Web复核 init 返回异常的迭代次数。");
        return (salt, serverPublic, iterationsRaw.Value, protocol, challenge, "");
    }

    private static List<string> ServiceErrors(JsonDocument document)
    {
        var list = new List<string>();
        if (!document.RootElement.TryGetProperty("serviceErrors", out var errors) || errors.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in errors.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (item.TryGetProperty("code", out var code)) list.Add(code.ValueKind == JsonValueKind.String ? code.GetString() ?? "" : code.GetRawText());
            else list.Add("");
        }
        return list;
    }

    private static WebReviewResult Evaluate(int status, JsonDocument document, string stage)
    {
        var root = document.RootElement;
        if (status == 429) return new WebReviewResult(WebReviewOutcome.Failed, "Web复核 HTTP 429（请求过多）。");
        if (status == 407) return new WebReviewResult(WebReviewOutcome.Failed, "Web复核 HTTP 407（代理认证失败）。");
        if (status >= 500) return new WebReviewResult(WebReviewOutcome.Failed, $"Web复核 HTTP {status}（服务暂不可用）。");
        var errors = ServiceErrors(document);
        var auth = root.TryGetProperty("authType", out var authType) && authType.ValueKind == JsonValueKind.String
            ? (authType.GetString() ?? "").Trim().ToLowerInvariant() : "";
        var ecText = errors.Count > 0 ? errors[0] : null;
        long? ec = long.TryParse(ecText, out var parsed) ? parsed : null;

        if (stage == "complete" && errors.Count == 0 && status is 200 or 409 or 412)
        {
            if (status is 200 or 412 && auth is "sa" or "non-sa")
                return new WebReviewResult(WebReviewOutcome.Reviewed, $"密码验证通过（authType={auth}）。", false, AccountOutcome.PasswordCorrect);
            if (status == 412 && auth is "hsa" or "hsa2")
                return new WebReviewResult(WebReviewOutcome.RequiresUserAction, "需确认隐私或安全设置（HTTP 412）。");
            if (status is 200 or 409 && auth is "hsa" or "hsa2")
                return new WebReviewResult(WebReviewOutcome.RequiresUserAction, $"需要验证码二次验证（authType={auth}）。");
            if (status == 409 && auth == "sa")
                return new WebReviewResult(WebReviewOutcome.Reviewed, "密码验证通过（authType=sa）；安全设置待确认。", false, AccountOutcome.PasswordCorrect);
            if (auth == "dnu")
                return new WebReviewResult(WebReviewOutcome.RequiresUserAction, "账号需要在 Apple 官方页面完成后续操作（authType=dnu）。");
        }
        if (ec is not null)
        {
            if (stage == "init" && ec == -900007) return new WebReviewResult(WebReviewOutcome.Failed, "Web复核 init 未完成（ec=-900007）。");
            if (stage == "complete" && status == 401 && ec == -20283)
                return new WebReviewResult(WebReviewOutcome.Reviewed, "Apple 拒绝了本次账号信息（ec=-20283）。", false, AccountOutcome.PasswordIncorrect);
            if (ec is -22406 or -22025 or -22420)
                return new WebReviewResult(WebReviewOutcome.Failed, $"Web复核认证未完成（ec={ec}）。");
            var verdict = AppleVerdict.Classify(ec, Message(document));
            if (verdict.Outcome == AccountOutcome.PasswordCorrect)
                return new WebReviewResult(WebReviewOutcome.Failed, "Web复核错误列表含 ec=" + ec + "，不能确认登录成功。");
            var outcome = verdict.Outcome == AccountOutcome.Other
                ? new WebReviewResult(WebReviewOutcome.Failed, "Web复核异常（ec=" + ec + "）。")
                : new WebReviewResult(WebReviewOutcome.Reviewed, AppleVerdict.Text(verdict.Detail, 360), false, verdict.Outcome);
            return outcome;
        }
        if (status is 401 or 403) return new WebReviewResult(WebReviewOutcome.Failed, $"Web复核 HTTP {status}（被拒）。");
        return new WebReviewResult(WebReviewOutcome.Failed, $"Web复核未识别的响应（HTTP {status}）。");
    }

    private static string Message(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("serviceErrors", out var errors) || errors.ValueKind != JsonValueKind.Array) return "";
        foreach (var item in errors.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                return message.GetString() ?? "";
        return "";
    }

    private static Dictionary<string, string> SessionHeaders(Dictionary<string, string> headers)
    {
        var session = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (headers.TryGetValue("scnt", out var scnt) && scnt.Length > 0) session["scnt"] = scnt;
        if (headers.TryGetValue("x-apple-id-session-id", out var id) && id.Length > 0) session["X-Apple-ID-Session-Id"] = id;
        if (headers.TryGetValue("x-apple-auth-attributes", out var attributes) && attributes.Length > 0) session["X-Apple-Auth-Attributes"] = attributes;
        return session;
    }

    private static WebReviewResult Transport(Exception error, string stage)
    {
        var kind = AppleVerdict.KindOf(error);
        var text = kind switch
        {
            "timeout" => "超时",
            "tls" => "TLS/证书失败",
            "proxy" => "代理链路失败",
            "proxy_auth" => "代理认证失败",
            "server" => "Agent 服务不可用",
            "ratelimit" => "被限流",
            "protocol" => "响应异常",
            _ => "网络失败"
        };
        return new WebReviewResult(WebReviewOutcome.Failed, $"Web复核{stage} {text}。");
    }

    private static JsonDocument Parse(string body)
    {
        try { return JsonDocument.Parse(body.Length == 0 ? "{}"u8.ToArray() : Encoding.UTF8.GetBytes(body)); }
        catch (JsonException) { return JsonDocument.Parse("{}"u8.ToArray()); }
    }

    private static async Task<(int Status, string Body, Dictionary<string, string> Headers)> PostAsync(
        HttpClient client, Uri url, byte[] payload, IReadOnlyDictionary<string, string>? extra, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(payload) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/javascript, */*; q=0.01");
        request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("X-Apple-OAuth-Client-Type", "firstPartyAuth");
        request.Headers.TryAddWithoutValidation("X-Apple-Widget-Key", WidgetKey);
        request.Headers.TryAddWithoutValidation("X-Apple-OAuth-Client-Id", WidgetKey);
        request.Headers.TryAddWithoutValidation("X-Apple-OAuth-Redirect-URI", "https://www.icloud.com");
        request.Headers.TryAddWithoutValidation("X-Apple-OAuth-Require-Grant-Code", "true");
        request.Headers.TryAddWithoutValidation("X-Apple-OAuth-Response-Type", "code");
        request.Headers.TryAddWithoutValidation("X-Apple-OAuth-Response-Mode", "web_message");
        request.Headers.TryAddWithoutValidation("X-Apple-Trusted-Domain", "true");
        request.Headers.TryAddWithoutValidation("X-Apple-Locale", "zh_CN");
        request.Headers.TryAddWithoutValidation("Origin", "https://idmsa.apple.com");
        request.Headers.TryAddWithoutValidation("Referer", "https://idmsa.apple.com/");
        request.Headers.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/156.0.0.0 Safari/537.36");
        if (extra is not null)
            foreach (var pair in extra) request.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in response.Headers)
        {
            if (header.Key is "scnt" or "X-Apple-ID-Session-Id" or "X-Apple-Auth-Attributes" or "Retry-After")
                headers[header.Key.ToLowerInvariant()] = string.Join(",", header.Value);
        }
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[MaximumBody];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return ((int)response.StatusCode, Encoding.UTF8.GetString(buffer, 0, total), headers);
    }
}
