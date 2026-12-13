using System.Net.WebSockets;
using Node.Engine.Verification;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Node.Engine.Apple;

/// <summary>Short-lived Apple public headers handed to GSA/IDMSA.
/// Only device material; Apple credentials never reach this type.</summary>
public sealed record ApplePublicHeaders(string Md, string MdM, string MdRinfo, string MdLu, string DeviceId,
    string ClientInfo, string UserAgent, string Locale, string Country)
{
    public PlDict Cpd()
    {
        var cpd = new PlDict()
            .Add("X-Apple-I-MD", new PlString(Md))
            .Add("X-Apple-I-MD-M", new PlString(MdM))
            .Add("X-Apple-I-MD-RINFO", new PlString(MdRinfo))
            .Add("X-Apple-I-MD-LU", new PlString(MdLu))
            .Add("X-Mme-Device-Id", new PlString(DeviceId))
            .Add("bootstrap", new PlBool(true))
            .Add("loc", new PlString(Locale));
        if (Country.Length == 2) cpd.Add("cou", new PlString(Country));
        return cpd;
    }
}

/// <summary>Standard Anisette v3 client: one persistent identity per device slot.
/// The provider only ever receives device provisioning data.</summary>
public sealed class AppleAnisetteClient
{
    private const int MaximumResponse = 1024 * 1024;
    private const int MaximumSteps = 16;
    /// <summary>Per-endpoint slice of the stage budget. A working endpoint answers in 3–5 s
    /// through a provider exit, so 6 s keeps it and cuts a dead one short instead of letting
    /// it eat the whole budget.</summary>
    public const int PerOriginBudgetSeconds = 6;
    private readonly AppleVerificationSettings settings;
    private readonly AppleDeviceStateStore store;
    private readonly HttpClient apple;
    private readonly HttpClient provider;
    private readonly KeyedAsyncGate slotGates=new();
    private string? workingOrigin;
    private int headerActive;
    public int HeaderActive=>Volatile.Read(ref headerActive);

    public AppleAnisetteClient(AppleVerificationSettings settings, AppleDeviceStateStore? stateStore = null, HttpClient? appleClient = null, HttpClient? providerClient = null)
    {
        this.settings = settings;
        store = stateStore ?? new AppleDeviceStateStore(settings.DeviceDirectory);
        // The per-stage RequestStageRunner is authoritative. Keep the transport
        // ceiling above the configured stage budget instead of cutting requests
        // off at the old fixed ten seconds.
        apple = appleClient ?? AppleHttp.Create(null, settings.ExtraCaPem, TimeSpan.FromSeconds(30));
        provider = providerClient ?? AppleHttp.Create(null, null, TimeSpan.FromSeconds(30));
    }

    public AppleDeviceStateStore Store => store;
    public AppleVerificationSettings Settings => settings;

    /// <summary>Returns fresh public headers, provisioning the slot identity on first use.</summary>
    public Task<ApplePublicHeaders> GetHeadersAsync(string slot, AppleDeviceIdentity identity, CancellationToken token)
        => GetHeadersAsync(slot, identity, null, token);

    /// <summary>When route is supplied, Apple lookup/provisioning, the Anisette
    /// WebSocket and get_headers all use that exact proxy. No direct fallback.</summary>
    public async Task<ApplePublicHeaders> GetHeadersAsync(string slot, AppleDeviceIdentity identity, AppleProxyRoute? route, CancellationToken token, RequestStageRunner? stages=null, Action? provisioningCompleted=null, HttpClient? transport=null, HttpClient? provisioningTransport=null)
    {
        // 公共头与注册都只接受设备槽位（slot-N）；shared 之类共享身份一律拒绝，
        // 避免"头来自另一份 identifier/adi_pb"顶替当前设备。
        if (!slot.StartsWith("slot-", StringComparison.Ordinal))
            throw new InvalidOperationException("公共头/注册必须使用设备槽位(slot-N)，收到：" + slot);
        if (identity.AdiPb is null) await EnsureProvisionedAsync(slot, identity, route, token,stages,provisioningTransport);
        provisioningCompleted?.Invoke();
        var origins = Origins();
        // Evidence for the next run: the crash this guards against happened because the configured
        // array arrived empty/null, and nothing recorded it at the time.
        if (stages is not null && (settings.AnisetteOrigins is not { Length: > 0 } || settings.AnisetteOrigins.All(string.IsNullOrWhiteSpace)))
            await stages.TraceAsync("公共头/端点列表回退",
                $"configured={settings.AnisetteOrigins?.Length ?? -1} 个（含 null/空白）；使用内置端点").ConfigureAwait(false);
        Exception? last = null;
        foreach (var origin in origins)
        {
            // Each endpoint gets its own slice of the budget. Every stage call already builds a
            // fresh budget, so without this a dead endpoint could spend its whole slice (up to the
            // 10 s connect ceiling) before the next one is even tried.
            using var originScope = CancellationTokenSource.CreateLinkedTokenSource(token);
            originScope.CancelAfter(TimeSpan.FromSeconds(PerOriginBudgetSeconds));
            var originToken = originScope.Token;
            try
            {
                Interlocked.Increment(ref headerActive);
                try
                {
                    if(stages is not null)await stages.TraceAsync("公共头/任务线程请求","由当前任务线程直接发送独立限时请求");
                    var headers = await Stage(stages,"公共头/get_headers",ct=>RequestHeadersAsync(origin,identity,route,ct,transport),originToken,"endpoint_slice").ConfigureAwait(false);
                    workingOrigin = origin;return headers;
                }
                finally{Interlocked.Decrement(ref headerActive);}
            }
            catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
            {
                last = error is OperationCanceledException || (originScope.IsCancellationRequested && error is RequestStageTimeoutException)
                    ? new RequestStageTimeoutException("公共头/get_headers",TimeSpan.FromSeconds(PerOriginBudgetSeconds),error)
                    : error;
                // A sticky endpoint that just failed must not stay first in line.
                if (string.Equals(workingOrigin,origin,StringComparison.OrdinalIgnoreCase)) workingOrigin = null;
            }
        }
        if(last is RequestStageTimeoutException headerTimeout)throw headerTimeout;
        throw new InvalidOperationException("Anisette 公共头获取失败（所有注入服务器均不可用）。", last);
    }

    private async Task EnsureProvisionedAsync(string slot, AppleDeviceIdentity identity, AppleProxyRoute? route, CancellationToken token,RequestStageRunner? stages,HttpClient? transport=null)
    {
        using var gate=await slotGates.EnterAsync(slot,token).ConfigureAwait(false);
        {
            if (identity.AdiPb is not null) return; // another waiter already finished it
            var refreshed = store.LoadOrCreate(slot);
            if (refreshed.AdiPb is not null) { identity.AdiPb = refreshed.AdiPb; return; }
            Exception? last = null;
            foreach (var origin in Origins())
            {
                try
                {
                    await ProvisionAsync(origin, identity, route, token,stages,transport).ConfigureAwait(false);
                    store.Save(slot, identity);
                    workingOrigin = origin;
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error) { last = error; }
            }
            if(last is RequestStageTimeoutException registrationTimeout)throw registrationTimeout;
            throw new InvalidOperationException("Anisette provisioning 失败（所有注入服务器均不可用）。", last);
        }
    }

    private IEnumerable<string> Origins()
    {
        var list = settings.UsableAnisetteOrigins().ToList();
        if (workingOrigin is not null)
        {
            list.RemoveAll(item => string.Equals(item, workingOrigin, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, workingOrigin);
        }
        foreach (var item in list)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            if (!Uri.TryCreate(item.Trim().TrimEnd('/'), UriKind.Absolute, out var uri)) continue;
            if (uri.Scheme is not ("https" or "http")) continue;
            yield return uri.GetLeftPart(UriPartial.Authority);
        }
    }

    private static Task<T> Stage<T>(RequestStageRunner? stages,string name,Func<CancellationToken,Task<T>> request,CancellationToken token,string tokenKind="stage_budget")
        =>stages is null?request(token):stages.RunAsync(name,request,token,tokenKind);
    private static Task Stage(RequestStageRunner? stages,string name,Func<CancellationToken,Task> request,CancellationToken token)
        =>stages is null?request(token):stages.RunAsync(name,request,token);

    private async Task ProvisionAsync(string origin, AppleDeviceIdentity identity, AppleProxyRoute? route, CancellationToken token,RequestStageRunner? stages,HttpClient? transport=null)
    {
        var (start, finish) = await Stage(stages,"设备注册/lookup",ct=>LookupAsync(identity.Profile,identity,route,ct,transport),token).ConfigureAwait(false);
        var scheme = origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        var socketUri = new Uri(scheme + origin[origin.IndexOf("://", StringComparison.Ordinal)..] + "/v3/provisioning_session");
        using var socket = new ClientWebSocket();
        if (route is not null) socket.Options.Proxy = new System.Net.WebProxy(route.Uri) { Credentials = route.Credential };
        await Stage(stages,"设备注册/WebSocket连接",ct=>socket.ConnectAsync(socketUri,ct),token).ConfigureAwait(false);
        var buffer = new byte[65536];
        for (var step = 0; step < MaximumSteps; step++)
        {
            token.ThrowIfCancellationRequested();
            using var payload = await Stage(stages,"设备注册/WebSocket响应",ct=>ReceiveJsonAsync(socket,buffer,ct),token).ConfigureAwait(false);
            var result = payload.RootElement.TryGetProperty("result", out var resultProperty) ? resultProperty.GetString() : null;
            Dictionary<string, object?> reply;
            switch (result)
            {
                case "GiveIdentifier":
                    reply = new() { ["identifier"] = identity.Identifier };
                    break;
                case "GiveStartProvisioningData":
                {
                    var response = await Stage(stages,"设备注册/startMachineProvisioning",ct=>PostPlistAsync(new Uri(start),new PlDict(),identity,route,ct,transport),token).ConfigureAwait(false);
                    reply = new() { ["spim"] = JsonValue(response["spim"]) };
                    break;
                }
                case "GiveEndProvisioningData":
                {
                    var cpim = payload.RootElement.TryGetProperty("cpim", out var value) ? JsonValue(value) : null;
                    if (cpim is null) throw new InvalidDataException("Anisette 缺少 cpim。");
                    var response = await Stage(stages,"设备注册/finishMachineProvisioning",ct=>PostPlistAsync(new Uri(finish),new PlDict().Add("cpim",new PlString(cpim)),identity,route,ct,transport),token).ConfigureAwait(false);
                    reply = new() { ["ptm"] = JsonValue(response["ptm"]), ["tk"] = JsonValue(response["tk"]) };
                    break;
                }
                case "ProvisioningSuccess":
                {
                    var adiPb = payload.RootElement.TryGetProperty("adi_pb", out var value) ? value.GetString() : null;
                    if (adiPb is not { Length: > 0 and <= 8192 } || !TryBase64(adiPb)) throw new InvalidDataException("Anisette 返回无效 adi_pb。");
                    identity.AdiPb = adiPb;
                    return;
                }
                default:
                    throw new InvalidDataException("Anisette 未知流程消息。");
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(reply);
            await Stage(stages,"设备注册/WebSocket发送",ct=>socket.SendAsync(new ArraySegment<byte>(bytes),WebSocketMessageType.Text,true,ct),token).ConfigureAwait(false);
        }
        throw new InvalidDataException("Anisette provisioning 未在限定步数内完成。");
    }

    private static async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket socket, byte[] buffer, CancellationToken token)
    {
        using var message = new MemoryStream(4096);
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (received.MessageType == WebSocketMessageType.Close)
                throw new InvalidDataException("Anisette WebSocket 被提前关闭。");
            if (received.MessageType != WebSocketMessageType.Text)
                throw new InvalidDataException("Anisette WebSocket 返回非文本帧。");
            message.Write(buffer, 0, received.Count);
            if (message.Length > MaximumResponse) throw new InvalidDataException("Anisette WebSocket 消息超出上限。");
            if (received.EndOfMessage) break;
        }
        return JsonDocument.Parse(message.ToArray());
    }

    private async Task<(string Start, string Finish)> LookupAsync(AppleDeviceProfile profile, AppleDeviceIdentity identity, AppleProxyRoute? route, CancellationToken token,HttpClient? transport=null)
    {
        using var routed = transport is null&&route is not null ? AppleHttp.Create(route, settings.ExtraCaPem, TimeSpan.FromSeconds(30)) : null;
        var client = transport ?? routed ?? apple;
        using var request = new HttpRequestMessage(HttpMethod.Get, settings.GsaLookup);
        AddProvisioningHeaders(request, profile, identity);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new HttpRequestException("lookup 未返回 200。", null, response.StatusCode);
        var body = await AppleHttp.ReadBoundedAsync(response, MaximumResponse, token).ConfigureAwait(false);
        if (Plist.Parse(body) is not PlDict root || root.Dict("urls") is not { } urls) throw new InvalidDataException("lookup 返回格式无效。");
        var start = urls.Str("midStartProvisioning");
        var finish = urls.Str("midFinishProvisioning");
        if (string.IsNullOrWhiteSpace(start) || string.IsNullOrWhiteSpace(finish)) throw new InvalidDataException("lookup 缺少 provisioning 地址。");
        if (!Uri.TryCreate(start, UriKind.Absolute, out var startUri) || startUri.Scheme != "https" ||
            !Uri.TryCreate(finish, UriKind.Absolute, out var finishUri) || finishUri.Scheme != "https" ||
            !IsAppleHost(startUri) || !IsAppleHost(finishUri)) throw new InvalidDataException("provisioning 地址不是 Apple HTTPS 主机。");
        return (start, finish);
    }

    private static bool IsAppleHost(Uri uri)
        => uri.Host.EndsWith(".apple.com", StringComparison.OrdinalIgnoreCase) && uri.UserInfo.Length == 0;

    private async Task<PlDict> PostPlistAsync(Uri url, PlDict fields, AppleDeviceIdentity identity, AppleProxyRoute? route, CancellationToken token,HttpClient? transport=null)
    {
        using var routed = transport is null&&route is not null ? AppleHttp.Create(route, settings.ExtraCaPem, TimeSpan.FromSeconds(30)) : null;
        var client = transport ?? routed ?? apple;
        var body = Plist.WriteXml(new PlDict().Add("Header", new PlDict()).Add("Request", fields));
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/x-xml-plist");
        AddProvisioningHeaders(request, identity.Profile, identity);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode != System.Net.HttpStatusCode.OK)
            throw new HttpRequestException("provisioning 未返回 200。", null, response.StatusCode);
        var payload = await AppleHttp.ReadBoundedAsync(response, MaximumResponse, token).ConfigureAwait(false);
        if (Plist.Parse(payload) is not PlDict root || root.Dict("Response") is not { } answer) throw new InvalidDataException("provisioning 返回格式无效。");
        if (answer.Dict("Status") is { } status && status.Int("ec") is { } code && code != 0)
            throw new InvalidDataException("provisioning 被拒绝 (ec=" + code + ")。");
        return answer;
    }

    private async Task<ApplePublicHeaders> RequestHeadersAsync(string origin, AppleDeviceIdentity identity, AppleProxyRoute? route, CancellationToken token,HttpClient? transport)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string?>
        {
            ["identifier"] = identity.Identifier,
            ["adi_pb"] = identity.AdiPb
        });
        var payload = await RequestHeaderPayloadAsync(origin, body, route, token, transport).ConfigureAwait(false);
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        string? Field(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (Field("result") != "Headers") throw new InvalidDataException("get_headers 返回 result 非 Headers。");
        var md = Field("X-Apple-I-MD"); var mdM = Field("X-Apple-I-MD-M"); var rinfo = Field("X-Apple-I-MD-RINFO");
        if (string.IsNullOrEmpty(md) || string.IsNullOrEmpty(mdM) || string.IsNullOrEmpty(rinfo))
            throw new InvalidDataException("get_headers 缺少公共头。");
        foreach (var value in new[] { md, mdM, rinfo })
            if (value.Length > 4096 || value.Contains('\r') || value.Contains('\n')) throw new InvalidDataException("公共头格式无效。");
        var locale = "en_US";
        var country = "US";
        var lu = Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(identity.Identifier))).ToLowerInvariant();
        return new ApplePublicHeaders(md, mdM, rinfo.Trim(), lu, identity.DeviceId,
            identity.Profile.ClientInfo, identity.Profile.UserAgent, locale, country);
    }

    /// <summary>get_headers carries a fixed, read-only device body, so replaying it once
    /// on a fresh connection is safe when a pooled keep-alive dies before the response.
    /// A real server answer (any status) never reaches the replay branch.</summary>
    private async Task<byte[]> RequestHeaderPayloadAsync(string origin,byte[] body,AppleProxyRoute? route,CancellationToken token,HttpClient? transport)
    {
        // The owner (a worker session) supplies one long-lived client, so a refresh is
        // just another POST on the existing tunnel. Only the device-registration path
        // has no owner yet and still builds one client for its single call.
        using var owned=transport is null&&route is not null?AppleHttp.Create(route, null, TimeSpan.FromSeconds(30)):null;
        var client=transport??owned??provider;
        for(var attempt=0;;attempt++)
        {
            try
            {
                using var request=new HttpRequestMessage(HttpMethod.Post,new Uri(origin + "/v3/get_headers")) { Content = new ByteArrayContent(body) };
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
                if(response.StatusCode!=System.Net.HttpStatusCode.OK)
                    throw new HttpRequestException("get_headers 未返回 200。", null, response.StatusCode);
                return await AppleHttp.ReadBoundedAsync(response, 65536, token).ConfigureAwait(false);
            }
            catch(Exception error) when(attempt==0&&!token.IsCancellationRequested&&IsStalePooledConnection(error))
            {
                // The pooled connection died before answering. The handler has already
                // dropped it, so the same client can open a fresh tunnel and resend once.
            }
        }
    }

    /// <summary>A connection that died before any usable response: the request was
    /// never answered, so it is safe to replay. Server answers and cancellation are not.</summary>
    private static bool IsStalePooledConnection(Exception error)
        =>error is HttpRequestException { HttpRequestError: System.Net.Http.HttpRequestError.ResponseEnded or System.Net.Http.HttpRequestError.ConnectionError }
          ||error is HttpRequestException { InnerException: IOException }
          ||error is IOException;

    private static void AddProvisioningHeaders(HttpRequestMessage request, AppleDeviceProfile profile, AppleDeviceIdentity identity)
    {
        var identifier = Convert.FromBase64String(identity.Identifier);
        request.Headers.TryAddWithoutValidation("X-Mme-Client-Info", profile.ClientInfo);
        request.Headers.TryAddWithoutValidation("User-Agent", profile.UserAgent);
        request.Headers.TryAddWithoutValidation("X-Apple-I-MD-LU", Convert.ToHexString(SHA256.HashData(identifier)).ToLowerInvariant());
        request.Headers.TryAddWithoutValidation("X-Mme-Device-Id", identity.DeviceId);
        request.Headers.TryAddWithoutValidation("X-Apple-I-Client-Time", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("X-Apple-I-TimeZone", "UTC");
        request.Headers.TryAddWithoutValidation("X-Apple-Locale", "en_US");
    }

    private static string? JsonValue(PlValue? value) => value switch
    {
        PlString text => text.Value,
        PlData data => Convert.ToBase64String(data.Value),
        PlInt integer => integer.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => null
    };

    private static string? JsonValue(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();

    private static bool TryBase64(string value)
    {
        try { _ = Convert.FromBase64String(value); return true; }
        catch (FormatException) { return false; }
    }
}
