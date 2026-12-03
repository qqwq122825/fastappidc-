using System.Diagnostics;
using System.Net;
using Node.Engine.Verification;

namespace Node.Engine.Apple;

/// <summary>Device-bound public headers plus the slot they belong to. Held by a Registry device.</summary>
public sealed class AppleDeviceContext : IProxyBoundDevice
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private ApplePublicHeaders headers;
    private long stamp;
    private int uses;
    private int generation=1;

    public AppleDeviceContext(string slot, AppleDeviceProfile profile, ApplePublicHeaders headers, long stamp,
        string proxyAddress, bool publicHeadersThroughProxy, int reuseLimit)
    {
        Slot = slot; Profile = profile; this.headers = headers; this.stamp = stamp;
        ProxyAddress = proxyAddress; PublicHeadersThroughProxy = publicHeadersThroughProxy;
        ReuseLimit = Math.Clamp(reuseLimit, 1, 1000000);
    }
    public string Slot { get; }
    public AppleDeviceProfile Profile { get; }
    public string ProxyAddress { get; private set; }
    public bool PublicHeadersThroughProxy { get; }
    public int ReuseLimit { get; }
    public int Uses => Volatile.Read(ref uses);

    public async Task<ApplePublicHeaders> GetAsync(AppleAnisetteClient anisette, TimeSpan lifetime, CancellationToken token,RequestStageRunner? stages=null)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (uses < ReuseLimit && Stopwatch.GetElapsedTime(stamp) < lifetime)
            { uses++; if(stages is not null)await stages.TraceAsync("公共头/缓存领取",$"use={uses}/{ReuseLimit}; generation={generation}; refreshed=false");return headers; }
            var identity = anisette.Store.LoadOrCreate(Slot);
            var route = PublicHeadersThroughProxy ? AppleProxyRoute.Parse(ProxyAddress) : null;
            headers = await anisette.GetHeadersAsync(Slot, identity, route, token,stages).ConfigureAwait(false);
            stamp = Stopwatch.GetTimestamp(); uses = 1;generation++;
            if(stages is not null)await stages.TraceAsync("公共头/缓存领取",$"use=1/{ReuseLimit}; generation={generation}; refreshed=true");
            return headers;
        }
        finally { gate.Release(); }
    }

    public async Task RebindProxyAsync(AppleAnisetteClient anisette,string proxyAddress,CancellationToken token,RequestStageRunner? stages=null)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var identity=anisette.Store.LoadOrCreate(Slot);
            var route=PublicHeadersThroughProxy?AppleProxyRoute.Parse(proxyAddress):null;
            headers=await anisette.GetHeadersAsync(Slot,identity,route,token,stages).ConfigureAwait(false);
            ProxyAddress=proxyAddress;stamp=Stopwatch.GetTimestamp();uses=0;generation++;
        }
        finally{gate.Release();}
    }

    public async Task MoveProxyAsync(string proxyAddress,CancellationToken token,RequestStageRunner? stages=null)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ProxyAddress=proxyAddress;
            if(stages is not null)await stages.TraceAsync("公共头/缓存换入口",$"use={uses}/{ReuseLimit}; generation={generation}; refreshed=false");
        }
        finally{gate.Release();}
    }
}

/// <summary>Resolves fresh Anisette headers for a device lease, or the shared slot when
/// the task runs without a device pool.</summary>
public interface IAppleHeadersSource
{
    Task<ApplePublicHeaders> GetAsync(RegisteredDevice? device, CancellationToken token);
    Task<ApplePublicHeaders> GetAsync(RegisteredDevice? device,RequestStageRunner stages,CancellationToken token)
        =>stages.RunAsync("公共头/get_headers",ct=>GetAsync(device,ct),token);
}

public sealed class AppleHeadersSource(AppleAnisetteClient anisette, AppleVerificationSettings settings) : IAppleHeadersSource
{
    public async Task<ApplePublicHeaders> GetAsync(RegisteredDevice? device,RequestStageRunner stages,CancellationToken token)
    {
        if(device?.State is AppleDeviceContext context)return await context.GetAsync(anisette,settings.HeaderLifetime,token,stages).ConfigureAwait(false);
        var slot=AppleDeviceStateStore.SlotName(-1);var identity=anisette.Store.LoadOrCreate(slot);
        return await anisette.GetHeadersAsync(slot,identity,null,token,stages).ConfigureAwait(false);
    }

    public async Task<ApplePublicHeaders> GetAsync(RegisteredDevice? device, CancellationToken token)
    {
        if (device?.State is AppleDeviceContext context) return await context.GetAsync(anisette, settings.HeaderLifetime, token).ConfigureAwait(false);
        var slot = device?.State is AppleDeviceContext bound ? bound.Slot : AppleDeviceStateStore.SlotName(-1);
        var identity = anisette.Store.LoadOrCreate(slot);
        return await anisette.GetHeadersAsync(slot, identity, token).ConfigureAwait(false);
    }
}

/// <summary>Real GSA SRP verification: init (no password proof) then complete (M1/M2).
/// Network or environment failures never become a password verdict.</summary>
public sealed class AppleGsaVerifier : IAccountVerifier, IAccountVerifierSessionFactory
{
    private readonly IAppleHeadersSource headersSource;
    private readonly AppleVerificationSettings settings;

    public AppleGsaVerifier(AppleVerificationSettings settings, AppleAnisetteClient anisette)
    {
        this.settings = settings;
        headersSource = new AppleHeadersSource(anisette, settings);
    }

    public AppleGsaVerifier(AppleVerificationSettings settings, IAppleHeadersSource headersSource)
    {
        this.settings = settings;
        this.headersSource = headersSource;
    }

    public IAccountVerifierSession CreateSession() => new Session(this);

    public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request, CancellationToken token)
    {
        await using var session=CreateSession();
        return await session.VerifyAsync(request,token).ConfigureAwait(false);
    }

    private async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request, Session session, CancellationToken token)
    {
        var stages = request.Stages ?? new RequestStageRunner(TimeSpan.FromSeconds(15));
        AccountCredentials credentials;
        ApplePublicHeaders headers;
        try
        {
            credentials = await stages.RunAsync("读取账号", ct => request.Record.ReadCredentialsAsync(ct).AsTask(), token).ConfigureAwait(false);
            headers = await headersSource.GetAsync(request.Device,stages,token).ConfigureAwait(false);
        }
        catch (RequestStageTimeoutException) { throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { return Failure(error); }

        var route = AppleProxyRoute.Parse(request.ProxyAddress);
        var http = session.Client(route,request.ProxyAddress,headers.UserAgent);
        var srp = new AppleSrpClient(credentials.Account, credentials.Password, paddedPublicKey: false);
        AccountVerificationResult Timed(AccountVerificationResult result)=>result with{SrpComputeMicroseconds=srp.ComputeMicroseconds};
        var cpd = headers.Cpd();
        var initBody = Plist.WriteXml(new PlDict()
            .Add("Header", new PlDict().Add("Version", new PlString("1.0.1")))
            .Add("Request", new PlDict()
                .Add("cpd", cpd)
                .Add("u", new PlString(credentials.Account))
                .Add("A2k", new PlData(srp.PublicKey))
                .Add("ps", new PlArray([new PlString(AppleSrpClient.ProtocolS2k), new PlString(AppleSrpClient.ProtocolS2kFo)]))
                .Add("o", new PlString("init"))));

        int status;
        PlDict response;
        try
        {
            (status, response) = await stages.RunAsync("GSA/init",
                ct => PostAsync(http, settings.GsaEndpoint, initBody, headers, ct), token).ConfigureAwait(false);
        }
        catch (RequestStageTimeoutException) { throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { return Timed(Failure(error)); }
        if (status != 200) return Timed(HttpFailure(status));

        var answer = response.Dict("Response") ?? new PlDict();
        var statusNode = answer.Dict("Status") ?? new PlDict();
        var ec = statusNode.Int("ec");
        var em = statusNode.Str("em") ?? "";
        if (ec is null || ec != 0)
        {
            var verdict = AppleVerdict.Classify(ec, em);
            if (verdict.Outcome == AccountOutcome.PasswordIncorrect)
                return Timed(Result(AccountOutcome.Other, "INIT_NO_PROOF", "init 未提交密码证明，无法判断密码。", status));
            return Timed(Result(verdict.Outcome, verdict.Code, verdict.Detail, status, em));
        }

        var salt = answer.Data("s");
        var serverPublic = answer.Data("B");
        var iterations = answer.Int("i");
        var protocol = answer.Str("sp");
        var challenge = answer["c"];
        if (salt is null || serverPublic is null || iterations is null || protocol is null || challenge is null)
            return Timed(Result(AccountOutcome.Other, "INIT_CHALLENGE", "init 缺少 SRP 挑战字段。", status));
        try { srp.ComputeProof(salt, serverPublic, (int)iterations.Value, protocol); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException)
        { return Timed(Result(AccountOutcome.Other, "SRP_PROTOCOL", "SRP 挑战无法处理：" + AppleVerdict.Text(error.Message, 120), status)); }

        var completeBody = Plist.WriteXml(new PlDict()
            .Add("Header", new PlDict().Add("Version", new PlString("1.0.1")))
            .Add("Request", new PlDict()
                .Add("cpd", cpd)
                .Add("u", new PlString(credentials.Account))
                .Add("M1", new PlData(srp.M1))
                .Add("c", challenge)
                .Add("o", new PlString("complete"))));
        PlDict final;
        try
        {
            int finalStatus;
            (finalStatus, final) = await stages.RunAsync("GSA/complete",
                ct => PostAsync(http, settings.GsaEndpoint, completeBody, headers, ct), token).ConfigureAwait(false);
            status = finalStatus;
        }
        catch (RequestStageTimeoutException) { throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { return Timed(Failure(error)); }
        if (status != 200) return Timed(HttpFailure(status));

        var finalResponse = final.Dict("Response") ?? new PlDict();
        var finalStatusNode = finalResponse.Dict("Status") ?? new PlDict();
        var finalEc = finalStatusNode.Int("ec");
        var finalEm = finalStatusNode.Str("em") ?? "";
        if (finalEc is -22025 or -22420)
            return Timed(Result(AccountOutcome.Timeout, "EC:" + finalEc, "认证未完成，无法确定密码错误。", status, finalEm));
        var finalVerdict = AppleVerdict.Classify(finalEc, finalEm);
        if (finalVerdict.Outcome != AccountOutcome.PasswordCorrect)
            return Timed(Result(finalVerdict.Outcome, finalVerdict.Code, finalVerdict.Detail, status, finalEm));

        var proof = finalResponse.Data("M2");
        if (proof is null || !srp.VerifyServerProof(proof))
            return Timed(Result(AccountOutcome.Other, "NO_M2", "缺少或无法验证 GSA 服务器证明，未确认密码。", status));
        var au = (finalStatusNode.Str("au") ?? finalResponse.Str("au") ?? "").Trim();
        if (au.Length > 80) au = au[..80];
        var spd = AppleSpdInspector.Inspect(finalResponse.Data("spd"), srp.SessionKey, srp.SharedSecret, au);
        if (spd.Resolved && spd.Outcome is { } spdOutcome)
            return Timed(new AccountVerificationResult(spdOutcome,
                Evidence: new VerificationEvidence(status, spd.Code, "未执行", spd.Reason),
                Au: au.Length > 0 ? au : null));
        if (spd.Resolved && spd.Code == "SPD_UT4_2FA_ENABLED" && au.Length == 0)
            return Timed(new AccountVerificationResult(AccountOutcome.PasswordCorrect,
                Evidence: new VerificationEvidence(status, spd.Code, "未执行", spd.Reason)));
        if (au.Length > 0)
        {
            return Timed(new AccountVerificationResult(AccountOutcome.TwoFactor, Evidence: new VerificationEvidence(status, "AU:" + au, "未执行", "需要二次验证（au=" + au + "）"), Au: au));
        }
        return Timed(Result(AccountOutcome.PasswordCorrect, "EC:0", "", status));
    }

    private sealed class Session(AppleGsaVerifier owner) : IAccountVerifierSession
    {
        private HttpClient? http;
        private string routeKey="";

        public HttpClient Client(AppleProxyRoute? route,string proxyAddress,string userAgent)
        {
            var key=proxyAddress.Trim();
            if(http is not null&&StringComparer.Ordinal.Equals(routeKey,key))return http;
            http?.Dispose();
            routeKey=key;
            return http=AppleHttp.Create(route,owner.settings.ExtraCaPem,TimeSpan.FromSeconds(30),userAgent);
        }

        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
            =>owner.VerifyAsync(request,this,token);

        public ValueTask DisposeAsync()
        {
            http?.Dispose();http=null;routeKey="";
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<(int Status, PlDict Response)> PostAsync(HttpClient http, Uri endpoint, byte[] body, ApplePublicHeaders headers, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/x-xml-plist");
        request.Headers.TryAddWithoutValidation("X-MMe-Client-Info", headers.ClientInfo);
        request.Headers.TryAddWithoutValidation("User-Agent", headers.UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");
        request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        var payload = await AppleHttp.ReadBoundedAsync(response, 1024 * 1024, token).ConfigureAwait(false);
        if (status != 200) return (status, new PlDict());
        if (Plist.Parse(payload) is not PlDict root) throw new InvalidDataException("GSA 响应不是合法 plist。");
        return (status, root);
    }

    private static AccountVerificationResult Failure(Exception error)
    {
        // Provisioning/header failures are environment problems, never account verdicts.
        if (error is InvalidOperationException)
            return new AccountVerificationResult(AccountOutcome.Timeout,
                RetireDevice:true,Evidence: new VerificationEvidence(null, "ANISETTE", "未执行", "注入环境不可用（Anisette provisioning 或公共头失败）。"),Retryable:true);
        var verdict = AppleVerdict.FromTransport(error);
        return new AccountVerificationResult(verdict.Outcome,
            Evidence: new VerificationEvidence(null, verdict.Code, "未执行", verdict.Detail), Retryable: verdict.Outcome==AccountOutcome.Timeout);
    }

    private static AccountVerificationResult HttpFailure(int status)
    {
        var kind = status switch
        {
            407 => "NET_PROXY_AUTH",
            429 => "NET_RATELIMIT",
            404 or 501 => "NET_ENDPOINT",
            >= 500 => "NET_SERVER",
            _ => "NET_HTTP"
        };
        return new AccountVerificationResult(AccountOutcome.Timeout,
            Evidence: new VerificationEvidence(status, kind, "未执行", $"HTTP {status}；未获得 Apple 业务结论。"), Retryable: status is 407 or 429 or >=500,
            Recovery:status==503?RecoveryAction.ReplaceIpAndDevice:RecoveryAction.None);
    }

    private static AccountVerificationResult Result(AccountOutcome outcome, string code, string detail, int status, string? appleMessage = null)
    {
        var reason = detail.Length > 0 ? detail : AppleVerdict.Text(appleMessage);
        return new AccountVerificationResult(outcome,
            Evidence: new VerificationEvidence(status, AppleVerdict.Text(code, 200), "未执行", AppleVerdict.Text(reason)), Retryable: code==AppleVerdict.TryAgainCode);
    }
}
