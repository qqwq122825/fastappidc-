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

    public bool IsReadyForAccount(TimeSpan lifetime)
        =>Volatile.Read(ref uses)<ReuseLimit&&Stopwatch.GetElapsedTime(Volatile.Read(ref stamp))<lifetime;
    private async Task RefreshAsync(AppleAnisetteClient anisette,CancellationToken token,RequestStageRunner? stages,Func<string,HttpClient>? transport=null)
    {
        var identity=anisette.Store.LoadOrCreate(Slot);
        var route=PublicHeadersThroughProxy?AppleProxyRoute.Parse(ProxyAddress):null;
        var headerClient=route is null||transport is null?null:transport(ProxyAddress);
        var fresh=await anisette.GetHeadersAsync(Slot,identity,route,token,stages,transport:headerClient).ConfigureAwait(false);
        headers=fresh;Volatile.Write(ref stamp,Stopwatch.GetTimestamp());Volatile.Write(ref uses,0);generation++;
    }
    public async Task PrepareForAccountAsync(AppleAnisetteClient anisette,TimeSpan lifetime,CancellationToken token,RequestStageRunner? stages=null,Func<string,HttpClient>? transport=null)
    {
        if(IsReadyForAccount(lifetime))return;
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if(!IsReadyForAccount(lifetime))await RefreshAsync(anisette,token,stages,transport).ConfigureAwait(false);
            if(stages is not null)await stages.TraceAsync("公共头/领号前就绪",$"use={uses}/{ReuseLimit}; generation={generation}");
        }
        finally{gate.Release();}
    }
    public async Task<ApplePublicHeaders> GetAsync(AppleAnisetteClient anisette, TimeSpan lifetime, CancellationToken token,RequestStageRunner? stages=null)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (uses < ReuseLimit && Stopwatch.GetElapsedTime(stamp) < lifetime)
            { uses++; if(stages is not null)await stages.TraceAsync("公共头/缓存领取",$"use={uses}/{ReuseLimit}; generation={generation}; refreshed=false");return headers; }
            await RefreshAsync(anisette,token,stages).ConfigureAwait(false);
            uses = 1;
            if(stages is not null)await stages.TraceAsync("公共头/缓存领取",$"use=1/{ReuseLimit}; generation={generation}; refreshed=true");
            return headers;
        }
        finally { gate.Release(); }
    }

    public async Task<ApplePublicHeaders> ClaimPreparedAsync(CancellationToken token,RequestStageRunner stages)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            uses=uses==int.MaxValue?uses:uses+1;
            await stages.TraceAsync("公共头/账号绑定",$"use={uses}/{ReuseLimit}; generation={generation}; admissionSnapshot=true");
            return headers; // TTL/quota were checked before admission. Retry uses the Session snapshot.
        }
        finally{gate.Release();}
    }

    public async Task RebindProxyAsync(AppleAnisetteClient anisette,string proxyAddress,CancellationToken token,RequestStageRunner? stages=null,IAccountVerifierTransport? transport=null)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Headers are fetched directly now, so a new exit is bookkeeping only: refetching here
            // used to cost one slow round trip per rotation (1.3 rotations per account).
            if(!PublicHeadersThroughProxy)
            {
                ProxyAddress=proxyAddress;
                if(stages is not null)await stages.TraceAsync("公共头/换入口不重取","公共头直连，换入口只更新绑定").ConfigureAwait(false);
                return;
            }
            var identity=anisette.Store.LoadOrCreate(Slot);
            var route=PublicHeadersThroughProxy?AppleProxyRoute.Parse(proxyAddress):null;
            var headerClient=route is null?null:transport?.Anisette(proxyAddress);
            headers=await anisette.GetHeadersAsync(Slot,identity,route,token,stages,transport:headerClient).ConfigureAwait(false);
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
    Task PrepareForAccountAsync(RegisteredDevice? device,RequestStageRunner stages,CancellationToken token,Func<string,HttpClient>? transport=null)=>Task.CompletedTask;
    bool IsReadyForAccount(RegisteredDevice? device)=>true;
    Task<ApplePublicHeaders> GetAsync(RegisteredDevice? device, CancellationToken token);
    Task<ApplePublicHeaders> GetAsync(RegisteredDevice? device,RequestStageRunner stages,CancellationToken token)
        =>stages.RunAsync("公共头/get_headers",ct=>GetAsync(device,ct),token);
}

public sealed class AppleHeadersSource(AppleAnisetteClient anisette, AppleVerificationSettings settings) : IAppleHeadersSource
{
    public Task PrepareForAccountAsync(RegisteredDevice? device,RequestStageRunner stages,CancellationToken token,Func<string,HttpClient>? transport=null)
        =>device?.State is AppleDeviceContext context?context.PrepareForAccountAsync(anisette,settings.HeaderLifetime,token,stages,transport):Task.CompletedTask;
    public bool IsReadyForAccount(RegisteredDevice? device)
        =>device?.State is not AppleDeviceContext context||context.IsReadyForAccount(settings.HeaderLifetime);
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
public sealed class AppleGsaVerifier : IAccountVerifier, IAccountVerifierSessionFactory, IAccountVerifierPreparation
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

    public Task PrepareForAccountAsync(RegisteredDevice? device,RequestStageRunner stages,CancellationToken token)
        =>headersSource.PrepareForAccountAsync(device,stages,token);
    public bool IsReadyForAccount(RegisteredDevice? device)=>headersSource.IsReadyForAccount(device);
    public IAccountVerifierSession CreateSession() => new Session(this,-1);
    /// <summary>按 worker 槽位建会话：会话名（=出口 IP）在槽位上保持固定。</summary>
    public IAccountVerifierSession CreateSession(int workerSlot) => new Session(this,workerSlot);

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
            headers = await session.HeadersAsync(request,stages,token).ConfigureAwait(false);
        }
        catch (AccountPreparationStoppedException) { throw; }
        catch (RequestStageTimeoutException) { throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { return Failure(error); }

        var route = session.RouteFor(request.ProxyAddress);
        var http = session.Client(route,request.ProxyAddress);
        var srp = new AppleSrpClient(credentials.Account, credentials.Password, paddedPublicKey: false);
        int? diagnosticStage=null;long? diagnosticEc=null;string? diagnosticHsc=null;string? diagnosticAu=null;string spdDiagnostic="";
        AccountVerificationResult Timed(AccountVerificationResult result)
        {
            var evidence=SoftwareDiagnostics.Final(result)??new VerificationEvidence();
            evidence=evidence with{Stage=diagnosticStage,Ec=diagnosticEc,Hsc=diagnosticHsc,Au=diagnosticAu,SpdDiagnostic=spdDiagnostic};
            return result with{Evidence=SoftwareDiagnostics.Sanitize(evidence,credentials.Account,credentials.Password),SrpComputeMicroseconds=srp.ComputeMicroseconds};
        }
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
        PlDict response;diagnosticStage=0;
        try
        {
            (status, response) = await stages.RunAsync("GSA/init",
                ct => PostAsync(http, settings.GsaEndpoint, initBody, headers, ct,request.RouteIsValid), token).ConfigureAwait(false);
        }
        catch (RequestStageTimeoutException) { throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { return Timed(Failure(error)); }
        if (status != 200) return Timed(HttpFailure(status,response.Str("_error")));

        var answer = response.Dict("Response") ?? new PlDict();
        var statusNode = answer.Dict("Status") ?? new PlDict();
        var ec = statusNode.Int("ec");diagnosticEc=ec;diagnosticHsc=statusNode.Str("hsc")??statusNode.Str("HSC")??answer.Str("hsc")??answer.Str("HSC");diagnosticAu=statusNode.Str("au")??answer.Str("au");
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

        diagnosticStage=1;diagnosticEc=null;diagnosticHsc=null;diagnosticAu=null;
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
                ct => PostAsync(http, settings.GsaEndpoint, completeBody, headers, ct,request.RouteIsValid), token).ConfigureAwait(false);
            status = finalStatus;
        }
        catch (RequestStageTimeoutException) { throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) { return Timed(Failure(error)); }
        if (status != 200) return Timed(HttpFailure(status,final.Str("_error")));

        var finalResponse = final.Dict("Response") ?? new PlDict();
        var finalStatusNode = finalResponse.Dict("Status") ?? new PlDict();
        var finalEc = finalStatusNode.Int("ec");diagnosticEc=finalEc;diagnosticHsc=finalStatusNode.Str("hsc")??finalStatusNode.Str("HSC")??finalResponse.Str("hsc")??finalResponse.Str("HSC");diagnosticAu=finalStatusNode.Str("au")??finalResponse.Str("au");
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
        spdDiagnostic=$"rule={spd.Rule}; decrypted={spd.Decrypted}; resolved={spd.Resolved}; ut={spd.Ut}; authmode={spd.AuthMode}; phone.2fa={spd.HasTwoFactorPhone}; code={spd.Code}";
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

    private sealed class Session : IAccountVerifierSession,IAccountVerifierPreparation,IAccountVerifierTransport,Node.Engine.Verification.IRouteRotator,IGatewayRouteProvider
    {
        private readonly AppleGsaVerifier owner;
        public Session(AppleGsaVerifier owner,int workerSlot) : this(owner)
            => sessionSeed = workerSlot>=0 ? "w"+workerSlot.ToString("x") : "c"+Interlocked.Increment(ref sessionCounter).ToString("x");
        private Session(AppleGsaVerifier owner){ this.owner=owner; }
        private HttpClient? http;
        private string routeKey="";
        private HttpClient? headersHttp;
        private string headersKey="";
        private AccountRecord? headerRecord;
        private RegisteredDevice? headerDevice;
        private ApplePublicHeaders? accountHeaders;
        private ApplePublicHeaders? preparedHeaders;
        private RegisteredDevice? preparedDevice;
        private long preparedAt;
        /// <summary>Public-header transport owned by this worker: created once per proxy
        /// route and reused for every refresh (including the replay), rebuilt only when the
        /// route actually changes, disposed with the session. Never the GSA client, which
        /// may install an extra CA root that the anisette origins must not trust.</summary>
        // Registration reuses these: same client objects, same pools, no per-call handlers.
        public HttpClient Anisette(string proxyAddress)=>HeaderClient(proxyAddress);
        public HttpClient Apple(string proxyAddress)=>Client(RouteFor(proxyAddress),proxyAddress);
        /// <summary>网关模式下的会话标识：换代次即换 IP（同一代次内保持同一出口）。</summary>
        private int routeGeneration;
        private int sessionEpoch;
        /// <summary>
        /// 失败需要换出口时调用：先请网关对该会话执行 /update（实测立即换 IP、会话名不变）；
        /// 如果 /update 失败，再退一步换会话名（新会话 = 新 IP）。两种方式都不需要改代码里的会话逻辑。
        /// </summary>
        public void RotateRoute()
        {
            Interlocked.Increment(ref routeGeneration);
            var gateway=owner.settings.Gateway;
            if(gateway is null)return;
            var updated=false;
            if(gateway.UpdateUri(SessionId()) is { } update)
            {
                try
                {
                    using var http=new HttpClient{Timeout=TimeSpan.FromSeconds(3)};
                    using var response=http.GetAsync(update).GetAwaiter().GetResult();
                    updated=response.IsSuccessStatusCode;
                }
                catch(Exception){updated=false;}
            }
            if(!updated)Interlocked.Increment(ref sessionEpoch);   // 兜底：换会话名
            // 让下次请求重新建连：旧 keep-alive 连接还挂在旧 IP 上。
            gatewayA?.Dispose();gatewayA=null;gatewayB?.Dispose();gatewayB=null;
        }
        public AppleProxyRoute RouteFor(string address)
        {
            var gateway=owner.settings.Gateway;
            if(gateway is not null&&gateway.Matches(address))
                // 每个 worker 一个粘性会话：同一账号的 init/complete 及其重试都在同一出口 IP 上；
                // 只有"这个 IP 被判坏"（换代次）时才换会话 → 换 IP。
                return gateway.RouteForSession(SessionId());
            return AppleProxyRoute.Parse(address)!;
        }
        // 会话名按 worker 槽位固定：同一槽位在主任务期间、甚至跨任务都复用同一个粘性会话
        // （= 同一个出口 IP）。只有槽位未知时才退回进程内计数。
        private readonly string sessionSeed;
        private static int sessionCounter;
        // 会话名：正常情况固定（换 IP 由 /update 完成）；只有 /update 失败时才加代次后缀。
        private string SessionId()
        {
            var epoch=Volatile.Read(ref sessionEpoch);
            return epoch==0?sessionSeed.ToUpperInvariant():sessionSeed.ToUpperInvariant()+epoch.ToString("x");
        }
        public HttpClient HeaderClient(string? address)
        {
            var key=string.IsNullOrWhiteSpace(address)?"direct":address.Trim();
            if(headersHttp is not null&&StringComparer.Ordinal.Equals(headersKey,key))return headersHttp;
            headersHttp?.Dispose();headersKey=key;
            return headersHttp=AppleHttp.Create(key=="direct"?null:AppleProxyRoute.Parse(key),null,TimeSpan.FromSeconds(30));
        }
        public async Task PrepareForAccountAsync(RegisteredDevice? device,RequestStageRunner stages,CancellationToken token)
        {
            await owner.headersSource.PrepareForAccountAsync(device,stages,token,address=>HeaderClient(address)).ConfigureAwait(false);
            if(device?.State is AppleDeviceContext)return;
            if(IsReadyForAccount(device))return;
            preparedHeaders=await owner.headersSource.GetAsync(device,stages,token).ConfigureAwait(false);
            preparedDevice=device;preparedAt=Stopwatch.GetTimestamp();
        }
        public bool IsReadyForAccount(RegisteredDevice? device)
            =>device?.State is AppleDeviceContext?owner.headersSource.IsReadyForAccount(device):
              preparedHeaders is not null&&ReferenceEquals(preparedDevice,device)&&
              Stopwatch.GetElapsedTime(preparedAt)<owner.settings.HeaderLifetime&&owner.headersSource.IsReadyForAccount(device);

        // One logical account owns one header generation through all route-only retries.
        // The next account still goes through normal TTL/quota admission and acquisition.
        public async Task<ApplePublicHeaders> HeadersAsync(AccountVerificationRequest request,RequestStageRunner stages,CancellationToken token)
        {
            if(headerRecord!=request.Record||!ReferenceEquals(headerDevice,request.Device))
            {
                accountHeaders=null;headerRecord=request.Record;headerDevice=request.Device;
            }
            token.ThrowIfCancellationRequested();
            if(accountHeaders is not null)
            {
                await stages.TraceAsync("公共头/当前账号复用","保留当前账号的公共头；不重复领取、不消耗使用次数");
                return accountHeaders;
            }
            if(request.PreparedAdmission)
            {
                if(request.Device?.State is AppleDeviceContext preparedContext)
                    return accountHeaders=await preparedContext.ClaimPreparedAsync(token,stages).ConfigureAwait(false);
                if(preparedHeaders is not null&&ReferenceEquals(preparedDevice,request.Device))
                {accountHeaders=preparedHeaders;preparedHeaders=null;return accountHeaders;}
            }
            // Compatibility callers without the ordinary Worker's preparation gate.
            for(var failures=0;;failures=Math.Min(failures+1,9))
            {
                if(request.PreparationStop.IsCancellationRequested)throw new AccountPreparationStoppedException();
                try
                {
                    return accountHeaders=await owner.headersSource.GetAsync(request.Device,stages,token).ConfigureAwait(false);
                }
                catch(Exception error)when(!token.IsCancellationRequested&&!SoftwareDiagnostics.IsUnrecoverable(error))
                {
                    if(request.PreparationStop.IsCancellationRequested)throw new AccountPreparationStoppedException();
                    using var retryStop=CancellationTokenSource.CreateLinkedTokenSource(token,request.PreparationStop);
                    // Header preparation is not an account request and cannot consume its
                    // retry budget or manufacture an account Timeout. Preserve device/route.
                    await stages.TraceAsync("公共头/已领号退避重试",RequestStageRunner.SafeReason(error));
                    var remaining=Math.Min(5000,500*(failures+1))+Random.Shared.Next(100,501);
                    while(remaining>0)
                    {
                        var slice=Math.Min(250,remaining);
                        try{await Task.Delay(slice,retryStop.Token).ConfigureAwait(false);}
                        catch(OperationCanceledException)when(request.PreparationStop.IsCancellationRequested&&!token.IsCancellationRequested)
                        {throw new AccountPreparationStoppedException();}
                        remaining-=slice;
                        // This is intentional preparation wait, not a lost account worker.
                        await stages.TraceAsync("公共头/已领号等待","退避等待中；当前账号尚未发起业务请求");
                    }
                }
            }
        }

        // No default User-Agent: every Apple request sets it per request from the device
        // headers, so one client can serve registration and verification without doubling it.
        // 网关模式：整个任务只保留两条长连接池客户端，失败重试在两者间轮换 = 新连接 = 新出口 IP。
        private HttpClient? gatewayA;
        private HttpClient? gatewayB;
        public HttpClient Client(AppleProxyRoute? route,string proxyAddress)
        {
            if(owner.settings.Gateway is not null&&owner.settings.Gateway.Matches(proxyAddress))
            {
                var flip=(Interlocked.CompareExchange(ref routeGeneration,0,0)&1)==1;
                return flip
                    ? gatewayB??=AppleHttp.Create(route,owner.settings.ExtraCaPem,TimeSpan.FromSeconds(30))
                    : gatewayA??=AppleHttp.Create(route,owner.settings.ExtraCaPem,TimeSpan.FromSeconds(30));
            }
            // 网关模式下换出口 = 换代次：键里带上代次，旧客户端被释放、旧连接断开。
            var key=proxyAddress.Trim()+"#"+Volatile.Read(ref routeGeneration);
            if(http is not null&&StringComparer.Ordinal.Equals(routeKey,key))return http;
            http?.Dispose();
            routeKey=key;
            return http=AppleHttp.Create(route,owner.settings.ExtraCaPem,TimeSpan.FromSeconds(30));
        }

        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
            =>owner.VerifyAsync(request,this,token);

        public ValueTask DisposeAsync()
        {
            http?.Dispose();http=null;routeKey="";
            gatewayA?.Dispose();gatewayA=null;gatewayB?.Dispose();gatewayB=null;
            headersHttp?.Dispose();headersHttp=null;headersKey="";accountHeaders=null;headerDevice=null;headerRecord=null;preparedHeaders=null;preparedDevice=null;
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<(int Status, PlDict Response)> PostAsync(HttpClient http, Uri endpoint, byte[] body, ApplePublicHeaders headers, CancellationToken token,Func<bool>? routeIsValid=null)
    {
        token.ThrowIfCancellationRequested();
        if(routeIsValid?.Invoke()==false)throw new ProxyLeaseExpiredException();
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/x-xml-plist");
        request.Headers.TryAddWithoutValidation("X-MMe-Client-Info", headers.ClientInfo);
        request.Headers.TryAddWithoutValidation("User-Agent", headers.UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "*/*");
        request.Headers.TryAddWithoutValidation("Accept-Language", "en-US,en;q=0.9");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var status = (int)response.StatusCode;
        var payload = await AppleHttp.ReadBoundedAsync(response, 1024 * 1024, token).ConfigureAwait(false);
        if (status != 200) return (status, new PlDict().Add("_error",new PlString(System.Text.Encoding.UTF8.GetString(payload))));
        PlDict root;
        try{root=Plist.Parse(payload) as PlDict??throw new InvalidDataException("GSA 响应不是合法 plist。");}
        catch(Exception e)when(e is not (OperationCanceledException or OutOfMemoryException)){throw new GsaResponseException(status,System.Text.Encoding.UTF8.GetString(payload),e);}
        return (status, root);
    }

    private sealed class GsaResponseException(int status,string raw,Exception inner):IOException("GSA 响应解析失败",inner)
    {public int Status{get;}=status;public string Raw{get;}=raw;}
    private static AccountVerificationResult Failure(Exception error)
    {
        var evidence=SoftwareDiagnostics.FromException(error);
        if(error is ProxyLeaseExpiredException)return new(AccountOutcome.Timeout,Evidence:evidence with{BusinessCode="PROXY_LEASE_EXPIRED",Reason="入口租约已过期，本次请求未发送；等待新入口。"},Retryable:true,Recovery:RecoveryAction.ReplaceIp);
        if(error is GsaResponseException response)evidence=evidence with{HttpStatus=response.Status,SoftwareError=evidence.SoftwareError! with{Category="Protocol",RawError=response.Raw,RawErrorTruncated=response.Raw.Length>2048}};
        var verdict=AppleVerdict.FromTransport(error);
        if(error is InvalidOperationException)return new(AccountOutcome.Timeout,RetireDevice:true,Evidence:evidence with{BusinessCode="ANISETTE"},Retryable:true);
        return new(verdict.Outcome,Evidence:evidence with{BusinessCode=verdict.Code},Retryable:verdict.Outcome==AccountOutcome.Timeout);
    }

    private static AccountVerificationResult HttpFailure(int status,string? raw)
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
            Evidence: new VerificationEvidence(status, kind, "未执行", $"HTTP {status}；未获得 Apple 业务结论。"){SoftwareError=new(){Category="HTTP",ErrorType="HttpResponse",Reason=$"HTTP {status}；未获得 Apple 业务结论。",RawError=raw??"",RawErrorTruncated=raw?.Length>2048}}, Retryable: status is 407 or 429 or >=500,
            Recovery:status==503?RecoveryAction.ReplaceIp:RecoveryAction.None);
    }

    private static AccountVerificationResult Result(AccountOutcome outcome, string code, string detail, int status, string? appleMessage = null)
    {
        var reason = detail.Length > 0 ? detail : AppleVerdict.Text(appleMessage);
        var evidence=new VerificationEvidence(status,AppleVerdict.Text(code,200),Reason:AppleVerdict.Text(reason));
        if(outcome==AccountOutcome.Other||AppleVerdict.IsRetryCode(code))evidence=evidence with{SoftwareError=new(){Category="Protocol",ErrorType=code,Reason=reason,RawError=appleMessage??reason}};
        return new AccountVerificationResult(outcome,Evidence:evidence,Retryable:AppleVerdict.IsRetryCode(code));
    }
}
