using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Apple;
using Node.Probes;

namespace Node.Host;

/// <summary>Loopback admin control and opt-in HTTP sharing on trusted private networks.</summary>
public static class Backend
{
    public static async Task RunAsync(string[] args)
    {
        var settingsStore = new ProxyApiSettingsStore();
        var savedPort=settingsStore.Load("self").ListenPort;
        var port = ReadPort(args,"--port",ReadPort(args,"--http-port",savedPort,allowZero:true),allowZero:true);
        var external = args.Contains("--external", StringComparer.Ordinal);
        if(args.Contains("--port",StringComparer.Ordinal)&&args.Contains("--http-port",StringComparer.Ordinal)&&port!=ReadPort(args,"--http-port",port,allowZero:true))throw new ArgumentException("本地和外部共用同一端口；--port 与旧 --http-port 参数不能不同。");
        var adminToken = Environment.GetEnvironmentVariable("NODE_HOST_TOKEN");
        if (string.IsNullOrWhiteSpace(adminToken)) adminToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        if (adminToken.Length < 16 || adminToken.Length > 1024) throw new ArgumentException("Invalid local control token configuration.");
        var adminDigest = TokenDigest(adminToken);
        var remoteUsers = external ? ReadRemoteUsers() : [];
        if (remoteUsers.Any(user => CryptographicOperations.FixedTimeEquals(user.Digest, adminDigest)))
            throw new ArgumentException("Local and remote access codes must differ.");

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders(); // Never put headers, tokens, credentials or request bodies in HTTP logs.
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 300 * 1024;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            if(external)options.ListenAnyIP(port);else options.Listen(IPAddress.Loopback,port);
        });
        var app = builder.Build();
        BackendOwnerWatchdog.SetStopAction(app.Lifetime.StopApplication);
        StallProbeTimeline.Attach(app,"EarlyApplicationMiddleware");
        var coordinators = new Dictionary<string, RunCoordinator>(StringComparer.Ordinal);
        var pools = new Dictionary<string, ProxyPoolService>(StringComparer.Ordinal);
        var fileDataRoot = Environment.GetEnvironmentVariable("NODE_DATA_DIR");
        var dataRoot = string.IsNullOrWhiteSpace(fileDataRoot) ? Path.Combine(AppContext.BaseDirectory, "data") : fileDataRoot;
        RunLog.Initialize("backend",dataRoot);
        // NODE_APPLE_MODE=real (default) drives the live GSA protocol; simulate keeps the
        // seeded local lab. Real mode never fabricates an Apple verdict.
        var appleMode = (Environment.GetEnvironmentVariable("NODE_APPLE_MODE") ?? "real").Trim().ToLowerInvariant();
        using var fileWorkspace = appleMode is "simulate" or "sim" or "mock"
            ? new DataFileWorkspace(dataRoot)
            : CreateAppleWorkspace(dataRoot);
        using var fileStopRegistration = app.Lifetime.ApplicationStopping.Register(fileWorkspace.Dispose);
        using var diagnosticSideband=new StallSidebandWriter(Path.Combine(dataRoot,"diagnostics"),fileWorkspace);
        var networkSync = new object();
        RunCoordinator? activeNetwork = null;
        var activeNetworkClient = "";
        var preparing = false;
        var preparingClient = "";
        long activeStartedTicks = 0;
        var cpuGate = new SemaphoreSlim(1, 1);
        var cpuBusy = false;
        var cpuClient = "";
        var controlPort = 0;
        var updateCommands = new UpdateCommandBroker();
        var html = LoadPage();

        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            var onControl = context.Connection.LocalPort == controlPort &&
                context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6?remote.MapToIPv4():remote);
            if (onControl &&
                (context.Request.Host.Port != controlPort ||
                 context.Request.Host.Host is not ("127.0.0.1" or "localhost")))
            { context.Response.StatusCode = 400; return; }
            var origin = context.Request.Headers.Origin.ToString();
            var expectedOrigin = context.Request.Scheme + "://" + context.Request.Host;
            if (origin.Length != 0 && !string.Equals(origin, expectedOrigin, StringComparison.OrdinalIgnoreCase))
            { context.Response.StatusCode = 403; return; }
            if (context.Request.Path is { } publicPath && (publicPath == "/" || publicPath == "/file-io.js")) { await next(context); return; }
            if ((context.Request.Path.StartsWithSegments("/file-download") || context.Request.Path.StartsWithSegments("/file-export-download"))) { await next(context); return; } // One-use, short-lived capability is checked by the download endpoint.
            var suppliedToken = context.Request.Headers["X-Node-Token"].ToString();
            if (suppliedToken.Length is < 1 or > 1024)
            { context.Response.StatusCode = 401; return; }
            var digest = TokenDigest(suppliedToken);
            if (onControl && CryptographicOperations.FixedTimeEquals(digest, adminDigest))
            {
                // Personal mode: native admin and the launcher's remote 'self' password share one workspace.
                context.Items["owner"] = "self";
                context.Items["admin"] = true;
            }
            else if (external && context.Connection.LocalPort == controlPort)
            {
                string? owner = null;
                // Visit every configured key, even after a match; avoid prefix/length comparisons.
                foreach (var user in remoteUsers)
                    if (CryptographicOperations.FixedTimeEquals(digest, user.Digest)) owner = user.Name;
                if (owner is null) { context.Response.StatusCode = 401; return; }
                context.Items["owner"] = owner;
                context.Items["admin"] = false;
            }
            else { context.Response.StatusCode = 401; return; }
            var method=context.Request.Method;var path=context.Request.Path.Value??"/";var record=method!="GET"||path.StartsWith("/file-download",StringComparison.Ordinal)||path.StartsWith("/file-export-download",StringComparison.Ordinal);var controlAction=path.EndsWith("/pause",StringComparison.Ordinal)||path.EndsWith("/resume",StringComparison.Ordinal)||path.EndsWith("/cancel",StringComparison.Ordinal);var started=Stopwatch.GetTimestamp();
            try{await next(context);}
            catch(Exception error){if(record)RunLog.Error("http",method+" "+path,error);throw;}
            finally{if(record)RunLog.Info("http",method+" "+path,$"status={context.Response.StatusCode} elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}"+(controlAction?$" client={RequestClient(context)} remoteIp={context.Connection.RemoteIpAddress}":""));}
        });

        app.MapGet("/", () => Results.Content(html, "text/html; charset=utf-8"));
        using (var fileScriptStream = typeof(Backend).Assembly.GetManifestResourceStream("Node.Host.file-io.js")!)
        using (var fileScriptReader = new StreamReader(fileScriptStream))
        {
            var fileScript = fileScriptReader.ReadToEnd(); app.MapGet("/file-io.js", () => Results.Content(fileScript, "text/javascript; charset=utf-8"));
        }
        DataFileEndpoints.Map(app, fileWorkspace, async (context, fileId, request) =>
        {
            var settings = settingsStore.Load((string)context.Items["owner"]!); ProxyApiSettingsStore.Validate(settings, requireUrl: true);
            lock (networkSync) { if (preparing || ActiveNetworkBusy() || fileWorkspace.ProxyFlowBusy) throw new InvalidOperationException("共享代理任务忙；未提取。"); preparing = true; preparingClient = RequestClient(context); }
            try
            {
                // First batch starts immediately; runtime replenisher checks deficits each1s.
                // Never block startup waiting for as many distinct IPs as worker slots.
                var pool=OwnPool(context);var owner=(string)context.Items["owner"]!;var firstClock=System.Diagnostics.Stopwatch.StartNew();
                async Task<IReadOnlyList<ProxyPoolNode>> FetchBatch(int requestedPoolSize,CancellationToken token)
                {
                    requestedPoolSize=Math.Clamp(requestedPoolSize,1,8192);
                    // Preserve all credential/query
                    // parameters except num. The saved URL itself is unchanged.
                    var batchUrl=new UriBuilder(settings.SourceUrl);var query=batchUrl.Query.TrimStart('?').Split('&',StringSplitOptions.RemoveEmptyEntries).Where(part=>!Uri.UnescapeDataString(part.Split('=')[0]).Equals("num",StringComparison.OrdinalIgnoreCase));batchUrl.Query=string.Join('&',query.Append($"num={requestedPoolSize}"));
                    token.ThrowIfCancellationRequested();var batch=await pool.ImportAsync(new ProxyPoolImportRequest{SourceUrl=batchUrl.Uri.AbsoluteUri,ProxyKind=ProxyKind.Socks5,ReplaceExisting=true,WorkConcurrency=request.Concurrency},token);token.ThrowIfCancellationRequested();
                    if(batch.Outcome!="Imported"||batch.LatestNodes.Count==0)throw new InvalidOperationException(batch.Message+(batch.RequiredIp.Length>0?" 白名单IP："+batch.RequiredIp:""));return batch.LatestNodes.Take(requestedPoolSize).ToArray();
                }
                var startToken=context.Items["file-start-token"] is CancellationToken supplied?supplied:app.Lifetime.ApplicationStopping;
                var first=await FetchBatch(request.LowIpMode?200:request.Concurrency,startToken);startToken.ThrowIfCancellationRequested();
                return fileWorkspace.StartSimulation(owner,fileId,request with{ProxyTimeoutSeconds=settings.TimeoutSeconds,ProxyRetryCount=settings.RetryCount,InitialProxyAgeMs=firstClock.ElapsedMilliseconds},first,FetchBatch);
            }
            finally { lock (networkSync) { preparing = false; preparingClient = ""; } }
        });
        DevicePoolSnapshotEndpoints.Map(app,fileWorkspace.DevicePoolDisplay);
        app.MapGet("/health", () => new HealthInfo
        { Pid = Environment.ProcessId, ListenPort=controlPort, Version = HealthInfo.CurrentVersion, ProcessorCount = Environment.ProcessorCount });
        // Global display-only state: no owner, task inputs, credentials or task results are exposed.
        app.MapGet("/activity", () =>
        {
            lock (networkSync)
            {
                var snapshot = activeNetwork?.Snapshot();
                return new ActivitySnapshot
                {
                    HostPid = Environment.ProcessId,
                    NetworkBusy = preparing || snapshot is { State: "Running" or "CheckingExitIp" or "Cancelling" },
                    NetworkState = preparing ? "Extracting" : snapshot?.State ?? "Idle",
                    NetworkClient = preparing ? preparingClient : activeNetworkClient,
                    CpuBusy = cpuBusy,
                    FileBusy = fileWorkspace.IsBusy,
                    CpuClient = cpuClient
                };
            }
        });
        // The command contract is intentionally independent from the desktop UI. A future
        // controller credential can be authorized here without changing update execution.
        app.MapGet("/updates/status", (HttpContext context) =>
            !(bool)context.Items["admin"]! ? Results.StatusCode(403) : Results.Json(updateCommands.Status(NodeUpdateBusy())));
        app.MapPost("/updates/request", (UpdateCommandRequest request, HttpContext context) =>
        {
            if (!(bool)context.Items["admin"]!) return Results.StatusCode(403);
            try { return Results.Json(updateCommands.Request(request, NodeUpdateBusy())); }
            catch (ArgumentException error) { return Results.BadRequest(new { error = error.Message }); }
        });
        app.MapPost("/updates/claim", (HttpContext context) =>
        {
            if (!(bool)context.Items["admin"]! || RequestClient(context) != "Native") return Results.StatusCode(403);
            var command = updateCommands.Claim(NodeUpdateBusy()); return command is null ? Results.NoContent() : Results.Json(command);
        });
        app.MapPost("/updates/retry", (HttpContext context) =>
        {
            if (!(bool)context.Items["admin"]! || RequestClient(context) != "Native") return Results.StatusCode(403);
            return Results.Json(updateCommands.Retry(NodeUpdateBusy()));
        });
        app.MapPost("/updates/satisfied", (HttpContext context) =>
        {
            if (!(bool)context.Items["admin"]! || RequestClient(context) != "Native") return Results.StatusCode(403);
            return Results.Json(updateCommands.Satisfy());
        });
        ProxyPoolService OwnPool(HttpContext context)
        {
            lock (networkSync)
            {
                var owner = (string)context.Items["owner"]!;
                if (!pools.TryGetValue(owner, out var pool)) { pool = new ProxyPoolService(); pools.Add(owner, pool); }
                return pool;
            }
        }
        RunCoordinator OwnCoordinator(string owner)
        {
            if (!coordinators.TryGetValue(owner, out var own))
            {
                own = new RunCoordinator(request => request.ProxyNodes.Count > 0
                    ? new ProxyBatchExecutor(request) : new GoogleProbeExecutor(request));
                coordinators.Add(owner, own);
            }
            return own;
        }
        bool ActiveNetworkBusy() => activeNetwork?.Snapshot() is { State: "Running" or "CheckingExitIp" or "Cancelling" };
        bool NodeUpdateBusy()
        {
            lock (networkSync) return preparing || ActiveNetworkBusy() || cpuBusy || fileWorkspace.IsBusy;
        }
        bool CoolingDown()
        {
            var snapshot = activeNetwork?.Snapshot();
            return snapshot is not null && !ActiveNetworkBusy() &&
                System.Diagnostics.Stopwatch.GetElapsedTime(activeStartedTicks).TotalMilliseconds < snapshot.ElapsedMs + 5000;
        }
        app.MapGet("/proxy-api/settings", (HttpContext context) =>
        {
            try { return Results.Json(settingsStore.Load((string)context.Items["owner"]!)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or ArgumentException)
            { return Results.Json(new { error = "无法读取配置文件或迁移旧配置；请检查全局配置目录的写入权限，必要时重新保存。" }, statusCode: 503); }
        });
        app.MapPost("/proxy-api/settings", (ProxyApiSettings settings, HttpContext context) =>
        {
            try { settingsStore.Save((string)context.Items["owner"]!, settings); return Results.Json(new { saved = true, directory=settingsStore.DirectoryPath }); }
            catch (ArgumentException error) { return Results.Json(new { error = error.Message }, statusCode: 400); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
            { return Results.Json(new { error = "配置保存失败；请检查 C:\\NodeController 的写入权限。没有提取 API 或发出检测请求。" }, statusCode: 503); }
        });
        app.MapPost("/proxy-api/connectivity", async (ProxyApiSettings settings,HttpContext context) =>
        {
            try{ProxyApiSettingsStore.Validate(settings,requireUrl:true);}
            catch(ArgumentException error){return Results.BadRequest(new{error=error.Message});}
            lock(networkSync)
            {
                if(preparing||ActiveNetworkBusy()||fileWorkspace.ProxyFlowBusy)return Results.Conflict(new{error="任务正在使用代理，请先停止任务再进行单代理连接测试。"});
                preparing=true;preparingClient=RequestClient(context);
            }
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,app.Lifetime.ApplicationStopping);
            try{return Results.Json(await new ProxyConnectivityService().TestAsync(settings,stop.Token));}
            catch(OperationCanceledException){return Results.Json(new{error="连接测试已取消。"},statusCode:499);}
            catch(Exception error)when(error is HttpRequestException or IOException or InvalidOperationException)
            {return Results.Json(new{error="连接测试失败："+GoogleProbeExecutor.DescribeFailure(error)},statusCode:503);}
            finally{lock(networkSync){preparing=false;preparingClient="";}}
        });
        app.MapPost("/proxy-api/test", async (ProxyApiSettings settings, HttpContext context) =>
        {
            try { ProxyApiSettingsStore.Validate(settings, requireUrl: true); }
            catch (ArgumentException error) { return Results.Json(new ProxyApiTestResponse { Outcome = "InvalidSettings", Message = error.Message }, statusCode: 400); }
            lock (networkSync)
            {
                if (preparing || ActiveNetworkBusy() || fileWorkspace.ProxyFlowBusy)
                    return Results.Json(new ProxyApiTestResponse { Outcome = "Busy", Message = "已有提取或检测进行中；本次没有排队、提取或发送 Google 请求。" }, statusCode: 409);
                if (CoolingDown())
                    return Results.Json(new ProxyApiTestResponse { Outcome = "Cooldown", Message = "请在上一检测批次结束至少五秒后手动测试。" }, statusCode: 429);
                preparing = true; preparingClient = RequestClient(context);
            }
            try
            {
                // Exactly one extraction of the original URL/query; never supplement from old pool nodes.
                var imported = await OwnPool(context).ImportAsync(new ProxyPoolImportRequest
                { SourceUrl = settings.SourceUrl, ProxyKind = settings.ProxyKind }, app.Lifetime.ApplicationStopping);
                if (imported.Outcome != "Imported")
                    return Results.Json(new ProxyApiTestResponse { Outcome = imported.Outcome, RequiredIp = imported.RequiredIp, Message = imported.Message });
                var selected = imported.LatestNodes.Take(settings.Concurrency).Select(node => node with { }).ToList();
                if (selected.Count == 0)
                    return Results.Json(new ProxyApiTestResponse { Outcome = "Malformed", Message = "本次 API 响应没有有效节点，未开始 Google 请求。" });
                app.Lifetime.ApplicationStopping.ThrowIfCancellationRequested();
                var request = new ProbeRequest
                {
                    ProxyKind = settings.ProxyKind, ProxyNodes = selected,
                    Count = selected.Count, Concurrency = selected.Count, RetryCount = settings.RetryCount,
                    TimeoutSeconds = settings.TimeoutSeconds, CheckExitIp = false
                };
                lock (networkSync)
                {
                    var own = OwnCoordinator((string)context.Items["owner"]!);
                    var snapshot = own.Start(request);
                    activeNetwork = own; activeNetworkClient = preparingClient;
                    activeStartedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                    return Results.Json(new ProxyApiTestResponse { Outcome = "Started", Snapshot = snapshot,
                        Message = $"本次提取 {imported.LatestNodes.Count} 个有效去重节点，仅检测前 {selected.Count} 个；不补足、不重复、不自动循环。" });
                }
            }
            catch (ArgumentException error) { return Results.Json(new ProxyApiTestResponse { Outcome = "InvalidSettings", Message = error.Message }, statusCode: 400); }
            catch (InvalidOperationException) { return Results.Json(new ProxyApiTestResponse { Outcome = "Busy", Message = "本次提取或任务创建被拒绝；没有自动重试。" }, statusCode: 409); }
            catch (OperationCanceledException) { return Results.Json(new ProxyApiTestResponse { Outcome = "Cancelled", Message = "服务正在停止，本次测试已取消。" }, statusCode: 503); }
            finally { lock (networkSync) { preparing = false; preparingClient = ""; } }
        });
        app.MapGet("/proxy-pool", (HttpContext context) => Results.Json(OwnPool(context).Snapshot()));
        app.MapPost("/proxy-pool/import", async (ProxyPoolImportRequest request, HttpContext context) =>
        {
            lock (networkSync)
            {
                if (preparing || ActiveNetworkBusy() || fileWorkspace.ProxyFlowBusy) return Results.Json(new { error = "已有提取或检测进行中。" }, statusCode: 409);
                preparing = true; preparingClient = RequestClient(context);
            }
            try { return Results.Json(await OwnPool(context).ImportAsync(request, app.Lifetime.ApplicationStopping)); }
            catch (ArgumentException error) { return Results.Json(new { error = error.Message }, statusCode: 400); }
            catch (InvalidOperationException) { return Results.Json(new { error = "一次提取尚未结束，请等待。" }, statusCode: 409); }
            catch (OperationCanceledException) { return Results.Json(new { error = "服务正在停止，提取已取消。" }, statusCode: 503); }
            finally { lock (networkSync) { preparing = false; preparingClient = ""; } }
        });
        app.MapGet("/status", (HttpContext context) =>
        {
            lock (networkSync)
            {
                var owner = (string)context.Items["owner"]!;
                var snapshot = coordinators.TryGetValue(owner, out var own) ? own.Snapshot() : null;
                return snapshot is null ? Results.NoContent() : Results.Json(snapshot);
            }
        });
        app.MapPost("/start", (ProbeRequest request, HttpContext context) =>
        {
            try
            {
                RunCoordinator.Validate(request);
                if (request.ProxyNodes.Count > 0) ProxyBatchExecutor.Validate(request);
                else GoogleProbeExecutor.ValidateProxy(request);
                lock (networkSync)
                {
                    var owner = (string)context.Items["owner"]!;
                    var own = OwnCoordinator(owner);
                    var replay = own.Replay(request);
                    if (replay is not null) return Results.Json(replay);
                    if (preparing || fileWorkspace.ProxyFlowBusy) return Results.Json(new { error = "Extraction is already running; no batch was queued." }, statusCode: 409);
                    var active = activeNetwork?.Snapshot();
                    var activeRunning = active is { State: "Running" or "CheckingExitIp" or "Cancelling" };
                    if (activeRunning && !ReferenceEquals(activeNetwork, own))
                        return Results.Json(new { error = "The shared network worker is busy; no batch was queued." }, statusCode: 409);
                    // No automatic retry. Keep at least five seconds between finite Google batches.
                    if (!activeRunning && active is not null &&
                        System.Diagnostics.Stopwatch.GetElapsedTime(activeStartedTicks).TotalMilliseconds < active.ElapsedMs + 5000)
                        return Results.Json(new { error = "Wait at least five seconds after the previous Google batch before explicitly starting another." }, statusCode: 429);
                    var before = own.Snapshot();
                    var snapshot = own.Start(request);
                    if (before?.RunId != snapshot.RunId)
                    {
                        activeNetwork = own;
                        activeNetworkClient = RequestClient(context);
                        activeStartedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
                    }
                    return Results.Json(snapshot);
                }
            }
            catch (ArgumentException error)
            { return Results.Json(new { error = error.Message }, statusCode: 400); }
            catch (InvalidOperationException)
            { return Results.Json(new { error = "A batch is already running, its RunId conflicts, or the session limit was reached." }, statusCode: 409); }
        });
        app.MapPost("/cancel", (HttpContext context) =>
        {
            RunCoordinator? own;lock(networkSync)coordinators.TryGetValue((string)context.Items["owner"]!,out own);
            var snapshot=own?.Cancel();return snapshot is null?Results.NoContent():Results.Json(snapshot);
        });
        app.MapPost("/cpu", async (CpuRequest request, HttpContext context) =>
        {
            if (request.Limit is < 2 or > 10_000_000 || request.Degree < 1 || request.Degree > Environment.ProcessorCount)
                return Results.Json(new { error = "CPU limit must be 2..10000000 and degree must be 1..ProcessorCount." }, statusCode: 400);
            if (!await cpuGate.WaitAsync(0))
                return Results.Json(new { error = "The shared CPU worker is busy; no work was queued." }, statusCode: 409);
            lock (networkSync)
            {
                cpuBusy = true;
                cpuClient = RequestClient(context);
            }
            try
            {
                var result = await Task.Run(() => CpuWorkload.CountPrimes(request, app.Lifetime.ApplicationStopping));
                return Results.Json(result);
            }
            catch (OperationCanceledException)
            { return Results.Json(new { error = "Backend is stopping; CPU work cancelled." }, statusCode: 503); }
            finally
            {
                lock (networkSync) { cpuBusy = false; cpuClient = ""; }
                cpuGate.Release();
            }
        });
        app.MapPost("/shutdown", (HttpContext context) =>
        {
            if (!(bool)context.Items["admin"]!) return Results.StatusCode(403);
            // Delay only shutdown acknowledgement, never network timing or concurrency evidence.
            _ = Task.Run(async () => { await Task.Delay(150); app.Lifetime.StopApplication(); });
            return Results.Json(new { state = "Stopping" });
        });

        using var stoppingRegistration = app.Lifetime.ApplicationStopping.Register(() =>
        {
            RunCoordinator[] owned;lock(networkSync)owned=coordinators.Values.ToArray();foreach(var coordinator in owned)coordinator.Cancel();
        });
        try
        {
            await app.StartAsync();
            var server = app.Services.GetRequiredService<IServer>();
            var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
            var controlUrl = addresses.Select(value => new Uri(value)).First(uri => uri.Scheme == "http");
            controlPort = controlUrl.Port;
            Console.WriteLine("READY " + JsonSerializer.Serialize(new
            {
                url = $"http://127.0.0.1:{controlPort}", pid = Environment.ProcessId, version = HealthInfo.CurrentVersion,buildId=HealthInfo.CurrentBuild,commitId=HealthInfo.CurrentCommit,buildDate=HealthInfo.CurrentBuildDate,
                externalUrl = external ? $"http://{Dns.GetHostName()}:{controlPort}" : ""
            }));
            await app.WaitForShutdownAsync();
        }
        finally
        {
            RunCoordinator[] owned;lock(networkSync)owned=coordinators.Values.ToArray();foreach(var coordinator in owned)coordinator.Dispose();
            await app.DisposeAsync();
            foreach (var pool in pools.Values) pool.Dispose();
            cpuGate.Dispose();
        }
    }

    private static byte[] TokenDigest(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    // This untrusted header labels the UI only; it never participates in authentication or ownership.
    private static string RequestClient(HttpContext context) =>
        string.Equals(context.Request.Headers["X-Node-Client"].ToString(), "native", StringComparison.Ordinal) ? "Native" : "Web";

    private static List<RemoteUser> ReadRemoteUsers()
    {
        var raw = Environment.GetEnvironmentVariable("NODE_REMOTE_USERS");
        if (string.IsNullOrWhiteSpace(raw)) throw new ArgumentException("External mode requires NODE_REMOTE_USERS with explicit user access keys.");
        Dictionary<string, string>? users;
        try { users = JsonSerializer.Deserialize<Dictionary<string, string>>(raw); }
        catch (JsonException) { throw new ArgumentException("Invalid external access-key configuration."); }
        if (users is null || users.Count is < 1 or > 100) throw new ArgumentException("Configure 1..100 remote users.");
        var result = new List<RemoteUser>();
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in users)
        {
            if (string.IsNullOrWhiteSpace(item.Key) || item.Key.Length > 64 || item.Key == "admin" ||
                string.IsNullOrWhiteSpace(item.Value) || item.Value.Length is < 1 or > 1024 || !unique.Add(item.Value))
                throw new ArgumentException("Remote users need distinct nonempty passwords and non-admin names.");
            result.Add(new(item.Key, TokenDigest(item.Value)));
        }
        return result;
    }

    /// <summary>Real Apple protocol composition: Anisette device slots, GSA SRP primary check,
    /// No secondary Web review. No credentials are stored, logged or echoed here.</summary>
    private static DataFileWorkspace CreateAppleWorkspace(string dataRoot)
    {
        var settings = AppleVerificationSettings.FromEnvironment(dataRoot);
        var anisette = new AppleAnisetteClient(settings);
        return new DataFileWorkspace(dataRoot,
            new AppleDeviceRegistrar(anisette),
            new AppleGsaVerifier(settings, anisette));
    }

    private static int ReadPort(string[] args, string name, int fallback, bool allowZero)
    {
        var raw = ReadValue(args, name);
        if (raw is null) return fallback;
        if (!int.TryParse(raw, out var value) || value > 65535 || value < (allowZero ? 0 : 1))
            throw new ArgumentException("Invalid listener port.");
        return value;
    }

    private static string? ReadValue(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        if (index < 0) return null;
        if (index == args.Length - 1) throw new ArgumentException("Missing required startup option value.");
        return args[index + 1];
    }

    private static string LoadPage()
    {
        using var stream = typeof(Backend).Assembly.GetManifestResourceStream("Node.Host.index.html")
            ?? throw new InvalidOperationException("Embedded UI resource is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private sealed record RemoteUser(string Name, byte[] Digest);
}
