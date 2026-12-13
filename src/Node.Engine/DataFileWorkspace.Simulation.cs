using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Node.Contracts;
using Node.Engine.Verification;
using Node.Engine.Apple;

namespace Node.Engine;

public sealed partial class DataFileWorkspace
{
    private const int PreferredProxyPoolTarget = 200;
    private const int BaseReadAheadRows = 100_000;
    private const int MaximumReadAheadRows = 100_000_000;
    private const long EstimatedReadAheadBytesPerRow = 256;
    private const int DeferredBusinessTimeoutLimit = 20;

    // Keep at least one 100k shard ready, then use a container-aware high-memory
    // window. On large servers the producer can reach EOF before verification;
    // smaller hosts retain a bounded sliding window instead of risking OOM.
    private static int ReadAheadCapacity(FileSimulationRequest options,long? availableMemoryBytes=null)
    {
        var rowsPerWorker = Math.Clamp((options.ProxyRetryCount + 2) * 16, 32, 128);
        var retryFloor = BaseReadAheadRows + (long)options.Concurrency * rowsPerWorker;
        var available = availableMemoryBytes ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        // Use at most half of the runtime's container-aware memory limit for queued row
        // metadata. A conservative 256-byte estimate includes channels, reorder bookkeeping
        // and indexes. Capacity is lazy: 64 GiB reaches the 100m-row safety cap, so a
        // typical ~50m-row / 2 GiB account file can be read through EOF ahead of validation.
        var memoryRows = available > 0 ? available / 2 / EstimatedReadAheadBytesPerRow : BaseReadAheadRows;
        var adaptive=(int)Math.Clamp(Math.Max(retryFloor,memoryRows), BaseReadAheadRows, MaximumReadAheadRows);
        return options.MaxBufferedRows>0?Math.Min(adaptive,Math.Clamp(options.MaxBufferedRows,BaseReadAheadRows,MaximumReadAheadRows)):adaptive;
    }

    public DataFileView StartSimulation(string owner, string sourceId, FileSimulationRequest options, IReadOnlyList<ProxyPoolNode>? proxyNodes = null, Func<int,CancellationToken,Task<IReadOnlyList<ProxyPoolNode>>>? refill = null)
    {
        ObjectDisposedException.ThrowIf(IsStopping,this);
        // This budget applies only to the local simulator, not the proxy concurrency setting.
        if (options.StartRow < 0 || options.Concurrency is < 1 or > 8192 || options.DelayMs is < 0 or > 60000 || options.MinDelayMs is < 1 or > 60000 || options.MaxDelayMs < options.MinDelayMs || options.MaxDelayMs > 60000 || options.SuccessPercent is < 0 or > 100)
            throw new ArgumentException("Mock concurrency 1..8192, delay 1..60000ms, success 0..100%.");
        if(options.MaxBufferedRows!=0&&options.MaxBufferedRows is <100000 or >100000000)throw new ArgumentException("Read-ahead limit must be 0 or 100000..100000000.");
        if(options.LowIpPoolTarget is <0 or >8192)throw new ArgumentException("低IP模式IP池目标必须为0..8192；0表示默认200。");
        if(options.DeviceCooldownSeconds is <0 or >3600)throw new ArgumentException("设备冷却秒数必须为0..3600，0表示关闭。");
        if(options.DeviceMaxUses<1)throw new ArgumentException("设备使用次数必须为正整数。");
        if(options.PublicHeaderReuse<1)throw new ArgumentException("公共头使用次数必须为正整数。");
        if(options.ProxyMaxUses is <0 or >1000000)throw new ArgumentException("入口轮换次数必须为0..1000000；0表示低IP模式。");
        if(options.PublicHeadersThroughProxy&&!options.UseProxyFlow)throw new ArgumentException("全局代理需要启用SOCKS5代理流程。");
        if(options.ProxyTtlSeconds is <1 or >3600)throw new ArgumentException("IP TTL无效。");
        if (options.ProxyTimeoutSeconds is < 1 or > 60 || options.ProxyRetryCount is < 0 or > 5) throw new ArgumentException();
        if(options.DeferredTimeoutLimit is <0 or >DeferredBusinessTimeoutLimit)throw new ArgumentException("末尾业务超时上限必须为0..20。");
        if (options.UseProxyFlow && (proxyNodes is null || proxyNodes.Count == 0 || proxyNodes.Any(p => p.ProxyKind != ProxyKind.Socks5 || !Uri.TryCreate("socks5://" + p.Address, UriKind.Absolute, out var u) || u.Port is < 1 or > 65535))) throw new ArgumentException("SOCKS5 pool is required.");
        var source = Find(owner, sourceId);
        if(source.View.ValidationStarted)throw new InvalidOperationException("历史/已启动任务仅可查看和导出，不支持重新校验；请选择新的TXT输入。");
        VerifySource(source);
        // Low-IP mode pools a shared entry set; the target is configurable (default 200).
        var lowIpTarget=options.LowIpPoolTarget>0?options.LowIpPoolTarget:PreferredProxyPoolTarget;
        var proxyPoolTarget=options.LowIpMode?lowIpTarget:options.Concurrency;
        ProxyPoolNode[] selectedProxyNodes=options.UseProxyFlow?proxyNodes!.Take(proxyPoolTarget).ToArray():[];
        var plan = options.UseProxyFlow ? new ProxySlotPlan(options.Concurrency, selectedProxyNodes.Length) : null;
        if (source.View.State == "Running" || !scanGate.Wait(0)) throw new InvalidOperationException("A file task is running.");
        Job? startingJob=null;
        try
        {
            var id = Guid.NewGuid().ToString("N");var created=DateTimeOffset.UtcNow;var local=created.ToOffset(TimeSpan.FromHours(8));var relative=Path.Combine("tasks",local.ToString("yyyy-MM-dd"),local.ToString("HH-mm-ss-fff")+"_"+id);var folder=Path.Combine(Path.GetDirectoryName(root)!,relative);Directory.CreateDirectory(folder);var selectedFirstRow=options.StartRow<=0?1:options.StartRow;long SelectedRows(long physicalRows)=>Math.Max(0,physicalRows-selectedFirstRow+1);
            File.WriteAllText(Path.Combine(folder,"README.txt"),"历史任务结果（只读，不支持重新校验）\n时间目录按UTC+8命名。job.json为任务元数据，rows.bin和*.idx为结果索引，调试开启时有attempts.jsonl/idx 与 debug-snapshots.jsonl（每约10秒一条详细快照：并发、设备/代理池、各阶段增量耗时、最慢出口）。\n新任务业务结果在 results.sqlite；预览最多100条，更多请按完整邮箱查询。账号密码/详情导出不再依赖原TXT；旧历史或原格式字节导出仍需原文件。请通过程序历史任务查看、筛选和导出，不要手动修改索引。\n");
            ExpiringProxyPool? livePool=null;
            if(options.UseProxyFlow)
            {
                // Low-IP mode targets200. Multi-IP mode targets the task concurrency.
                // Returned entries start work immediately; the one-second refiller fills the deficit.
                var ids=history.RegisterProxies(owner,id,selectedProxyNodes);
                livePool=new(proxyPoolTarget,options.ProxyTtlSeconds,refillFloor:options.LowIpMode?null:proxyPoolTarget,rotateBatches:refill is not null,keepSoleEntry:options.GatewayMode);livePool.Merge(selectedProxyNodes.Select((node,i)=>new LiveProxyEntry(node.Address,ids[i])).ToArray(),livePool.Timestamp-(long)(Math.Max(0,options.InitialProxyAgeMs)/1000d*TimeProvider.System.TimestampFrequency));
            }
            var initialPool=livePool?.Snapshot();
            var stopGraceSeconds=options.RowDeadlineSeconds>0?Math.Clamp(options.RowDeadlineSeconds+5,5,300):Math.Clamp(options.ProxyTimeoutSeconds*(options.ProxyRetryCount+2)*2+options.DeviceCooldownSeconds+65,30,300);
            var job = new Job { RunOptions=options,PreflightSource=source,Owner = owner, Folder = folder, SourcePath = source.SourcePath, ModifiedTicks = source.ModifiedTicks,
                Devices=options.UseDevicePool?DevicePoolFor(owner,options.Concurrency,options.DeviceCooldownSeconds):null,
                Cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token),StopRequested=new(), LivePool=livePool,Refill=refill, ProxyNodes = selectedProxyNodes.Select(p => p with { }).ToList(),
                View = new() { StartRow=options.StartRow,PublicHeadersThroughProxy=options.PublicHeadersThroughProxy,PublicHeaderReuse=options.PublicHeaderReuse,ResumeVersion=0,SqliteResultsVersion=1,WebReviewContractVersion=0,UseDevicePool=options.UseDevicePool,DeviceIndexVersion=options.UseDevicePool?1:0,SkipAfterAccountSuccess=options.SkipAfterAccountSuccess,VerificationEvidenceVersion=1,VerificationDurationVersion=1,SrpComputeDurationVersion=1,SrpBackend=SrpModularArithmetic.BackendName,DeviceMaxUses=options.UseDevicePool?options.DeviceMaxUses:0,Id = id, Name = source.View.Name, Source = source.View.Source, State = "Running",CreatedUtc=created.ToString("O"),ResultDirectory=relative, Mode = options.UseProxyFlow ? "ProxyGreetingMock_NoConnectTarget_NoGoogle" : "LocalMock_AccountPassword_NoNetwork", ProxyFlow = options.UseProxyFlow, ProxyNodeCount = selectedProxyNodes.Length,
                    ProxyActiveNodeCount=plan?.ActiveNodes??0,ProxySlotsPerNodeMin=plan?.Minimum??0,ProxySlotsPerNodeMax=plan?.Maximum??0,ProxyAssignmentVersion=options.UseProxyFlow?2:0,DebugMode=options.DebugMode,ProxyTtlSeconds=options.ProxyTtlSeconds,ProxyMaxUses=options.ProxyMaxUses,LowIpMode=options.LowIpMode,ProxyPoolTarget=livePool?.Target??0,ProxyPoolRefillFloor=livePool?.RefillFloor??0,ProxyPoolAvailable=initialPool?.Available??0,ProxyPoolUsable=initialPool?.Usable??0,ProxyPoolRetained=initialPool?.Retained??0,ProxyPoolDraining=initialPool?.Draining??0,ProxyPoolRotations=initialPool?.Rotations??0,
                    TotalBytes = source.View.TotalBytes, TotalRows = source.View.TotalRows>0?SelectedRows(source.View.TotalRows):0, RowsRead=SelectedRows(source.View.RowsRead.GetValueOrDefault()), PreflightBytes=source.View.PreflightBytes, PreflightRows=source.View.PreflightRows,HeaderEncoding=source.View.HeaderEncoding,DetectedRecordFormat=source.View.DetectedRecordFormat,SpeedAverageSeconds=1, Counts = Categories.ToDictionary(c => c, _ => 0L), Concurrency = options.Concurrency,
                    MockDelayMs = options.DelayMs, MockMinDelayMs = options.DelayMs > 0 ? options.DelayMs : options.MinDelayMs, MockMaxDelayMs = options.DelayMs > 0 ? options.DelayMs : options.MaxDelayMs, MockSuccessPercent = options.SuccessPercent, MockSeed = options.Seed, RowFormatValidation=options.ValidateRowFormat, QueueCapacity = ReadAheadCapacity(options),
                    ProcessorCount = Environment.ProcessorCount,StopGraceSeconds=stopGraceSeconds } };
            startingJob=job;
            job.DeviceBaseline=job.Devices?.Snapshot();
            job.View=job.View with{DeviceCooldownMs=job.Devices?.CooldownMilliseconds??0,RequestStageTimeoutSeconds=options.ProxyTimeoutSeconds};
            lock (sync) jobs[owner + ":" + id] = job;
            Save(job);Store(Path.Combine(OwnerRoot(owner), "current.json"), id);
            job.Runner = Task.Run(() => RunSimulationGuardedAsync(job, options)); return Get(owner,id);
        }
        catch(Exception startupError)
        {
            if(startingJob is {Runner:null} failed)
            {
                lock(sync)failed.View=failed.View with{State="Failed",Paused=false,Stopping=false,CurrentRowsPerSecond=0,Error="任务未启动："+DescribeSimulationFailure(startupError)};
                try{TaskFailureLog.Append(failed.Folder,failed.View.Id,startupError,"TaskStartup");}catch{}
                // Save targets metadata and history independently. A failed pointer must not
                // leave a Running job with no Runner to finish or cancel it.
                try{Save(failed);}catch{try{history.Upsert(failed.Owner,failed.View,failed.SourcePath);}catch{}}
                failed.Cancellation?.Dispose();failed.StopRequested?.Dispose();failed.StopRequested=null;
                ReleaseSimulationGate(failed);
            }
            else if(startingJob is null)scanGate.Release();
            // If a Runner was launched, its finally owns the permit, never this catch.
            throw;
        }
    }
    // Stable pseudo-random outcome, independent of task completion ordering and concurrency.
    private static ulong MockValue(long line, int seed)
    {
        var value = unchecked((ulong)line ^ (uint)seed);
        for (var i = 0; i < 32; i++) { value += 0x9e3779b97f4a7c15UL; value = (value ^ (value >> 30)) * 0xbf58476d1ce4e5b9UL; value = (value ^ (value >> 27)) * 0x94d049bb133111ebUL; value ^= value >> 31; }
        return value;
    }
    public static bool MockCorrect(long line, int seed, int successPercent) => MockValue(line,seed)%100 < (uint)successPercent;
    public static string MockOutcome(long line, int seed, int successPercent)
    {
        var roll = (int)(MockValue(line,seed)%100); if (roll < successPercent) return "PasswordCorrect";
        var rest = (roll-successPercent)*100/Math.Max(1,100-successPercent);
        // Timeout is a measured network outcome, never a synthetic account result.
        return rest < 60 ? "PasswordIncorrect" : rest < 70 ? "NotActivated" : rest < 80 ? "Locked" : rest < 88 ? "TwoFactor" : rest < 94 ? "NotExists" : "Other";
    }
    internal static string MockDetail(int code) => code switch
    {
        1 => "代理连接/协商失败（历史记录归超时）", 2 => "代理连接超时", 3 => "空行（已自动跳过）", 4 => "UTF-8错误（归其他）", 5 => "行过长（归其他）", 6 => "格式错误（归其他）", 7 => "随机模拟超时（历史记录）", 8 => "随机模拟其他", 9 => "代理池无可用入口（非超时）", 10 => "SOCKS5协商拒绝（非超时）", 11 => "代理连接失败（非超时）", 12 => "代理读写失败（非超时）", 14=>"代理连接超时（TCP连接）",15=>"代理连接超时（SOCKS5协商）",16=>"验证阶段超时",17=>"结果未回传（工作线程已退出，未获得业务结论，可重跑该行）",18=>"超过单行时限未返回结果（未获得业务结论，可重跑该行）",19=>"用户停止／未完成（未取得账号业务结论，可重跑此行）", _ => ""
    };
    private static string SafeTerminalMessage(Exception error)
    {
        var message=SoftwareDiagnostics.Redact(error.Message,240).Trim();
        return message.Length>240?message[..240]+"…":message;
    }
    private static string DescribeSimulationFailure(Exception error)
    {
        var message=SafeTerminalMessage(error);
        return error switch
        {
            InvalidDataException when message=="UTF8 only."=>"数据文件不是UTF-8编码，请转换后重试。",
            InvalidDataException when message=="Uncommitted result gap."=>"结果提交出现前序缺口；已保留连续可导出的结果。",
            InvalidOperationException when message=="Device unavailable."=>"设备槽不可用；账号尚未领取。",
            InvalidOperationException when message=="Device exhausted, busy or cooling down."=>"设备槽仍在使用或冷却；账号尚未领取。",
            InvalidOperationException when message=="Verifier must finish before device return."=>"设备验证尚未结束，不能归还设备槽。",
            InvalidOperationException when message=="Verifier returned invalid outcome."=>"校验器返回了不支持的结果分类。",
            RequestStageTimeoutException=>message,
            InvalidOperationException when message.StartsWith("开始位置第",StringComparison.Ordinal)=>message,
            InvalidOperationException when message.StartsWith("数据文件没有",StringComparison.Ordinal)=>message,
            InvalidOperationException=>"任务状态异常"+(message.Length==0?"。":"："+message),
            IOException=>"文件或网络I/O失败"+(message.Length==0?"。":"："+message),
            _=>error.GetType().Name+(message.Length==0?"":"："+message)
        };
    }
    private static async Task<TcpClient> OpenMockProxyAsync(string address, int timeoutSeconds, int retries, CancellationToken token, Action attempt, Action succeeded,Action<string>? stage=null)
    {
        var endpoint=new Uri("socks5://"+address);
        for(var i=0;;i++)
        {
            token.ThrowIfCancellationRequested();var client=new TcpClient();
            try
            {
                stage?.Invoke("TCPConnect");attempt();
                using(var connect=CancellationTokenSource.CreateLinkedTokenSource(token)){connect.CancelAfter(TimeSpan.FromSeconds(Math.Min(10,timeoutSeconds)));await client.ConnectAsync(endpoint.Host,endpoint.Port,connect.Token);}
                stage?.Invoke("SOCKS5Handshake");using var handshake=CancellationTokenSource.CreateLinkedTokenSource(token);handshake.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));var stream=client.GetStream();await stream.WriteAsync(new byte[]{5,1,0},handshake.Token);var reply=new byte[2];await stream.ReadExactlyAsync(reply,handshake.Token);
                if(reply[0]!=5||reply[1]!=0)throw new InvalidDataException("SOCKS5 no-auth negotiation rejected.");
                succeeded();return client; // NO CONNECT command or destination traffic.
            }
            catch(Exception e) when (!token.IsCancellationRequested && i<retries && e is SocketException or IOException or OperationCanceledException){client.Dispose();}
            catch{client.Dispose();throw;}
        }
    }
    private static bool PreparationCanRetry(Exception error)
    {
        // No ordinary device/header preparation failure may cancel the shared task.
        // The surrounding catch filter already excludes an explicit task/EOF cancellation;
        // HTTP 401/403/429, provider payload errors and transport failures therefore stay
        // worker-local and retry with the existing jittered backoff.
        return !SoftwareDiagnostics.IsUnrecoverable(error);
    }
    // Preserve explicit account verdicts. Only an actual timeout or an error
    // explicitly marked recoverable may enter the account retry policy.
    private static bool IsRetryableAccountResult(AccountVerificationResult result)
        =>result.Outcome==AccountOutcome.Timeout||result.Outcome==AccountOutcome.Other&&
          (result.Retryable||result.RetireDevice||result.Recovery!=RecoveryAction.None);
    private static bool IsRetryableAccountException(Exception error)
        =>SoftwareDiagnostics.IsTimeout(error)||error is SocketException or IOException or HttpRequestException or System.Security.Authentication.AuthenticationException||
          (error is AggregateException group?group.InnerExceptions.Any(IsRetryableAccountException):error.InnerException is {} inner&&IsRetryableAccountException(inner));
    private static bool IsServiceUnavailable(Exception error)
        =>error is HttpRequestException {StatusCode:System.Net.HttpStatusCode.ServiceUnavailable}||
          (error is AggregateException group?group.InnerExceptions.Any(IsServiceUnavailable):error.InnerException is {} inner&&IsServiceUnavailable(inner));
    private static bool IsExplicitProxyFailure(Exception error)
        =>AppleVerdict.KindOf(error) is "proxy" or "proxy_auth"||
          (error is AggregateException group?group.InnerExceptions.Any(IsExplicitProxyFailure):error.InnerException is {} inner&&IsExplicitProxyFailure(inner));
    private static bool IsDeviceOrPublicHeaderFailure(Exception error)
    {
        for(Exception? current=error;current is not null;current=current.InnerException)
        {
            var text=(current is RequestStageTimeoutException timeout?timeout.Stage+" ":"")+current.Message;
            if(text.Contains("公共头",StringComparison.OrdinalIgnoreCase)||text.Contains("Anisette",StringComparison.OrdinalIgnoreCase)||
                text.Contains("get_headers",StringComparison.OrdinalIgnoreCase)||text.Contains("设备注册",StringComparison.OrdinalIgnoreCase)||
                text.Contains("provisioning",StringComparison.OrdinalIgnoreCase))return true;
        }
        return false;
    }
    private static readonly VerificationEvidence AccountAlreadySucceeded=new(null,"ACCOUNT_ALREADY_SUCCEEDED","未执行","该账号已验证成功，已跳过");
    private readonly record struct MockLine(long Row, long Offset, long Length, long Span, int Status, byte Reason = 0, int ProxyIndex = -1, int DeviceIndex = 0,int DeviceUsed=0,int DeviceLimit=0,VerificationEvidence? Evidence=null,AccountKey? AccountKey=null,double VerificationElapsedMs=0,int TimeoutCount=0,int SrpComputeMicroseconds=0,bool DeferredRetry=false,string LastProxyAddress="");
    private sealed record TerminalTaskFailure(Exception Error,string Origin);
    private void ReleaseSimulationGate(Job job){if(Interlocked.Exchange(ref job.SimulationGateReleased,1)==0)scanGate.Release();}
    private async Task RunSimulationGuardedAsync(Job job,FileSimulationRequest options)
    {
        try{await SimulateAsync(job,options);}
        catch(Exception error)
        {
            // Includes startup/final-disposal failures outside the pipeline's try.
            var userStop=job.StopRequested?.IsCancellationRequested==true&&error is OperationCanceledException;
            var message=userStop?"任务已按用户请求停止。":DescribeSimulationFailure(error);
            if(!userStop)try{TaskFailureLog.Append(job.Folder,job.View.Id,error,"SimulationGuard");}catch(Exception logError){message+="；errors.txt写入失败："+logError.GetType().Name;}
            lock(sync)job.View=job.View with{State=userStop?"Cancelled":"Failed",Error=message,Paused=false,Stopping=false,RowsFinished=Math.Max(job.View.RowsFinished,job.View.RowsCommitted),ResultsAwaitingCommit=Math.Max(0,job.View.RowsFinished-job.View.RowsCommitted)};
            try{Save(job);}catch{}
        }
        finally{ReleaseSimulationGate(job);}
    }
    private async Task SimulateAsync(Job job, FileSimulationRequest options)
    {
        const long baseRows=0,baseBytes=0,baseElapsed=0;var firstRow=options.StartRow<=0?1:options.StartRow;
        using var failure = CancellationTokenSource.CreateLinkedTokenSource(job.Cancellation!.Token);
        using var dispatchStop = CancellationTokenSource.CreateLinkedTokenSource(failure.Token,job.StopRequested!.Token);
        const int LoadChunkRows=BaseReadAheadRows;
        var token = failure.Token;var dispatchToken=dispatchStop.Token; var capacity = ReadAheadCapacity(options);
        AccountSuccessIndex? accountSuccess=null;
        var requestStages=new RequestStageRunner(TimeSpan.FromSeconds(options.ProxyTimeoutSeconds));RequestStageTimeoutException? registrationTimeout=null;Exception? proxyPreparationFailure=null,sourceFailure=null;
        FileStream? records=null,deviceIndex=null,durationIndex=null,srpComputeIndex=null;VerificationEvidenceStore? evidenceStore=null;SqliteResultStore? sqlResults=null;var categoryStreams=new List<FileStream>();var gateReleased=false;
        TerminalTaskFailure? terminalFailure=null;var loggedFailures=new HashSet<Exception>();var errorLogWriteFailure="";
        void AbortTask(Exception error,string origin)
        {
            // A cancellation caused by another failure must never replace that failure.
            if(error is OperationCanceledException&&token.IsCancellationRequested)return;
            Interlocked.CompareExchange(ref terminalFailure,new(error,origin),null);
            failure.Cancel();
        }
        void LogTerminalFailure(Exception error,string origin)
        {
            if(loggedFailures.Contains(error))return;
            try
            {
                if(sqlResults is not null)sqlResults.LogTaskFailureAt(error,origin);
                else TaskFailureLog.Append(job.Folder,job.View.Id,error,origin);
                loggedFailures.Add(error);
            }
            catch(Exception loggingError){errorLogWriteFailure=loggingError.GetType().Name+": "+SafeTerminalMessage(loggingError);}
        }
        lock(sync)job.RequestStages=requestStages;
        var deviceCatalogue=options.UseDevicePool?new DeviceCatalogue(history,job.Owner,job.View.Id,capacity):null;
        var trace=options.DebugMode?Channel.CreateBounded<ProxyAttemptTrace>(new BoundedChannelOptions(capacity){SingleReader=true,FullMode=BoundedChannelFullMode.Wait}):null;
        long tracesWritten=0,proxyEntryFailures=0,businessTimeouts=0,deferredQueued=0,deferredCompleted=0,deferredResolved=0;
        bool ReportPreparationRouteFailure(ExpiringProxyPool.Lease lease,Exception error)
        {
            if(options.GatewayMode)
            {
                // 网关模式只有一条入口：这里只记一次故障计数，不摘除、不降分；
                // 换 IP 由 worker 侧 RotateProxyAsync（换代次）负责。
                if(IsExplicitProxyFailure(error))Interlocked.Increment(ref proxyEntryFailures);
                return false;
            }
            if(IsExplicitProxyFailure(error)){job.LivePool!.Evict(lease);Interlocked.Increment(ref proxyEntryFailures);return true;}
            if(IsServiceUnavailable(error))return false;
            job.LivePool!.ReportQualityFailure(lease);
            var retired=job.LivePool.ReportPreparationFailure(lease);if(retired)Interlocked.Increment(ref proxyEntryFailures);return retired;
        }
        var deferredTimeouts=new System.Collections.Concurrent.ConcurrentQueue<MockLine>();var deferredPhase="";
        var providerAttempt=0;
        using var refillStop=CancellationTokenSource.CreateLinkedTokenSource(token);
        // Declared before the refill loop so extraction failures can use the same sink.
        StreamWriter? errorDetailsWriter=null;
        object errorDetailsSync=new();
        long errorDetailsWritten=0;
        async Task RefillAsync()
        {
            if(job.LivePool is null)return;
            if(options.GatewayMode)return;   // 网关模式没有补池，也没有可退役的第二条入口
            try{while(true){await Task.Delay(1000,refillStop.Token);job.LivePool.RetireLowestQuality();if(job.Refill is null)continue;await WaitForResumeAsync(job,refillStop.Token);if(!job.LivePool.TryBeginRefill(out var requested))continue;var stamp=job.LivePool.Timestamp;providerAttempt++;
                try{var batch=await job.Refill(requested,refillStop.Token);refillStop.Token.ThrowIfCancellationRequested();var selected=batch.Take(requested).ToArray();var ids=history.RegisterProxies(job.Owner,job.View.Id,selected);await job.LivePool.MergeAsync(selected.Select((node,i)=>new LiveProxyEntry(node.Address,ids[i])).ToArray(),stamp,refillStop.Token);if(trace is not null)await trace.Writer.WriteAsync(new(0,providerAttempt,DateTimeOffset.UtcNow,"ProxyExtraction","",$"Requested:{requested};ImportedEntries:{selected.Length}",false,0),refillStop.Token);}
                catch(OperationCanceledException)when(refillStop.IsCancellationRequested){break;}
                catch(Exception error)
                {
                    job.LivePool.RefillFailed("补池失败；保留未过期入口，缺口等待下一秒补充。");
                    // Structured extraction record: exception type alone cannot tell a whitelist
                    // rejection from a transport failure. Source host only, no URL, no credentials.
                    var reason=RequestStageRunner.SafeReason(error);
                    var kind=RequestStageRunner.Classify(error);
                    WriteErrorDetail("X"+providerAttempt.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        $"{kind}: {reason}");
                    if(trace is not null)await trace.Writer.WriteAsync(new(0,providerAttempt,DateTimeOffset.UtcNow,"ProxyExtraction","",
                        $"Failed:{error.GetType().Name}: {reason}",true,0){FailureKind=kind},refillStop.Token);
                }
            }}catch(OperationCanceledException)when(refillStop.IsCancellationRequested){}
        }
        var refiller=RefillAsync();

        async Task WriteTraceAsync()
        {
            if(trace is null)return;
            try
            {
                await using var stream=new FileStream(Path.Combine(job.Folder,"attempts.jsonl"),FileMode.CreateNew,FileAccess.Write,FileShare.Read,65536,true);
                await using var offsets=new FileStream(Path.Combine(job.Folder,"attempts.idx"),FileMode.CreateNew,FileAccess.Write,FileShare.Read,65536,true);
                var jsonOptions=new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);var indexBytes=new byte[8];var newline=new byte[]{10};long written=0;var lastFlush=Stopwatch.GetTimestamp();
                async Task Flush(){await stream.FlushAsync();await offsets.FlushAsync();Interlocked.Exchange(ref tracesWritten,written);lastFlush=Stopwatch.GetTimestamp();}
                await foreach(var item in trace.Reader.ReadAllAsync())
                {
                    BinaryPrimitives.WriteInt64LittleEndian(indexBytes,stream.Position);await offsets.WriteAsync(indexBytes);var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(item,jsonOptions);await stream.WriteAsync(bytes);await stream.WriteAsync(newline);written++;
                    if(Stopwatch.GetElapsedTime(lastFlush).TotalMilliseconds>=500)await Flush();
                }
                await Flush();stream.Flush(true);offsets.Flush(true);
            }
            catch(Exception error){AbortTask(error,"AttemptTraceWriter");trace.Writer.TryComplete(error);throw;}
        }
        var traceWriter=WriteTraceAsync();
        if(trace is not null&&options.UseProxyFlow)trace.Writer.TryWrite(new(0,0,DateTimeOffset.UtcNow,"InitialProxyExtraction","","ImportedEntries:"+job.View.ProxyPoolAvailable,false,options.InitialProxyAgeMs));
        async Task DrainSidecars(){if(accountSuccess is not null)await accountSuccess.DisposeAsync();if(deviceCatalogue is not null)await deviceCatalogue.CompleteAsync();refillStop.Cancel();await refiller;trace?.Writer.TryComplete();await traceWriter;}
        var activeStages = new System.Collections.Concurrent.ConcurrentDictionary<string,int>(StringComparer.Ordinal);
        Dictionary<string,int> ActiveStageSnapshot()=>activeStages.Where(item=>item.Value>0).OrderByDescending(item=>item.Value).ThenBy(item=>item.Key,StringComparer.Ordinal).ToDictionary(item=>item.Key,item=>item.Value,StringComparer.Ordinal);
        void PublishPreflightProgress()
        {
            lock(sync)
            {
                var preload=job.PreflightSource?.View;if(preload is null)return;
                long SelectedRows(long physicalRows)=>Math.Max(0,physicalRows-firstRow+1);
                job.View=job.View with{RowsRead=Math.Max(job.View.RowsRead.GetValueOrDefault(),SelectedRows(preload.RowsRead.GetValueOrDefault())),TotalRows=preload.TotalRows>0?SelectedRows(preload.TotalRows):job.View.TotalRows};
            }
        }
        long accountsSkipped=job.View.AccountsSkipped;
        // One bounded sample per second; flushed into the terminal diagnostics so a slow
        // "设备准备" can be located in time instead of guessed from the final counters.
        var poolTimeline=new System.Collections.Concurrent.ConcurrentQueue<(int AtSec,int Leased,int Idle,int Registering,long PreparationFailures)>();
        var poolSampleTick=-1;
        void SamplePool()
        {
            if(job.Devices is null)return;
            var at=(int)(job.View.ElapsedMs/1000);
            if(at<=poolSampleTick)return;
            poolSampleTick=at;
            var snap=job.Devices.Snapshot();
            poolTimeline.Enqueue((at,snap.Leased,snap.Idle,snap.Registering,job.View.DevicePreparationFailures));
            while(poolTimeline.Count>3600)poolTimeline.TryDequeue(out _);
        }
        void PublishPool()
        {
            SamplePool();
            PublishPreflightProgress();PublishDevices(job);using(workspaceLock.Observe(sync,"PublishPool.Counters"))job.View=job.View with{AccountsSkipped=Interlocked.Read(ref accountsSkipped),ActiveStages=ActiveStageSnapshot(),DebugAttemptsWritten=Interlocked.Read(ref tracesWritten),BusinessTimeouts=Interlocked.Read(ref businessTimeouts),DeferredTimeoutsQueued=Interlocked.Read(ref deferredQueued),DeferredRetriesCompleted=Interlocked.Read(ref deferredCompleted),DeferredRetriesResolved=Interlocked.Read(ref deferredResolved),DeferredRetryPhase=deferredPhase};if(accountSuccess is not null)using(workspaceLock.Observe(sync,"PublishPool.AccountIndex"))job.View=job.View with{AccountsSucceeded=accountSuccess.SucceededAccounts,AccountSuccessWriteMs=accountSuccess.WriteMilliseconds,AccountSuccessWritten=accountSuccess.WrittenAccounts,AccountSuccessPendingPeak=accountSuccess.PendingPeak};
            if(job.LivePool is null)return;var pool=job.LivePool.Snapshot();using(workspaceLock.Observe(sync,"PublishPool.Proxy"))job.View=job.View with{ProxyNodeCount=pool.Available,ProxyPoolAvailable=pool.Available,ProxyPoolUsable=pool.Usable,ProxyPoolTarget=pool.Target,ProxyPoolRefillFloor=pool.RefillFloor,ProxyPoolExpired=pool.Expired,ProxyPoolEvicted=pool.Evicted,ProxyPoolCooling=pool.Cooling,ProxyPoolRefills=pool.Refills,ProxyPoolDraining=pool.Draining,ProxyPoolRetained=pool.Retained,ProxyPoolRotations=pool.Rotations,ProxyPoolState=pool.State,ProxyPoolError=pool.Error,ProxyEntryFailures=Interlocked.Read(ref proxyEntryFailures),BusinessTimeouts=Interlocked.Read(ref businessTimeouts),DeferredTimeoutsQueued=Interlocked.Read(ref deferredQueued),DeferredRetriesCompleted=Interlocked.Read(ref deferredCompleted),DeferredRetriesResolved=Interlocked.Read(ref deferredResolved),DeferredRetryPhase=deferredPhase,DebugAttemptsWritten=Interlocked.Read(ref tracesWritten)};
        }
        var input = Channel.CreateBounded<MockLine>(new BoundedChannelOptions(capacity) { SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        using var preparationStop=CancellationTokenSource.CreateLinkedTokenSource(token,job.StopRequested.Token);
        using var preparationWatcherStop=CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task WatchPreparationEnd()
        {
            try{await input.Reader.Completion.WaitAsync(preparationWatcherStop.Token);preparationStop.Cancel();}
            catch(OperationCanceledException)when(preparationWatcherStop.IsCancellationRequested){}
            catch{preparationStop.Cancel();}
        }
        var preparationWatcher=WatchPreparationEnd();
        var output = Channel.CreateBounded<MockLine>(new BoundedChannelOptions(capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        using var window = new SemaphoreSlim(capacity, capacity);
        using var process = Process.GetCurrentProcess(); var initialCpu = process.TotalProcessorTime.TotalMilliseconds;
        // Preserve the observed thread-count contract using one startup snapshot.
        // Live thread counts remain available in explicit diagnostic captures.
        var initialProcessThreads=process.Threads.Count;
        var clock = Stopwatch.StartNew(); long rows = baseRows, producedRows=baseRows, finishedRows=baseRows, committed = baseBytes, readTicks = 0, scanTicks = 0, commitTicks = 0;
        var initialBatchReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stageMetrics = new System.Collections.Concurrent.ConcurrentDictionary<string, long[]>(StringComparer.Ordinal);
        void RecordStage(string name, long started)
        {
            var elapsed = Math.Max(0, Stopwatch.GetTimestamp() - started);
            var metric = stageMetrics.GetOrAdd(name, static _ => new long[3]);
            Interlocked.Increment(ref metric[0]);
            Interlocked.Add(ref metric[1], elapsed);
            long previous;
            do { previous = Volatile.Read(ref metric[2]); if (previous >= elapsed) break; }
            while (Interlocked.CompareExchange(ref metric[2], elapsed, previous) != previous);
        }
        // Only claimed rows are tracked. Progress renews the inactivity watchdog;
        // total row age is diagnostic, not a deadline for a still-retrying worker.
        var pendingRows=new System.Collections.Concurrent.ConcurrentDictionary<long,(long ClaimedAt,long ProgressAt)>();
        long preparationStoppedRows=0,unreturnedRows=0;
        void TouchRow(long row)
        {
            if(pendingRows.TryGetValue(row,out var old)&&old.ProgressAt>0)
                pendingRows.TryUpdate(row,(old.ClaimedAt,Stopwatch.GetTimestamp()),old);
        }
        async ValueTask PublishResultAsync(MockLine item,CancellationToken cancellation)
        {
            // -1 means produced/queued, never an overdue missing result. Do not
            // resurrect an entry that the ordered consumer already removed.
            while(pendingRows.TryGetValue(item.Row,out var old)&&old.ProgressAt>0)
                if(pendingRows.TryUpdate(item.Row,(old.ClaimedAt,-1),old))break;
            await output.Writer.WriteAsync(item,cancellation);
        }
        void WriteErrorDetail(string id,string detail)
        {
            // Two-tier logging: the trace keeps a short summary, the full chain lands here.
            try
            {
                lock(errorDetailsSync)
                {
                    errorDetailsWriter??=new StreamWriter(new FileStream(Path.Combine(job.Folder,"error-details.jsonl"),FileMode.Append,FileAccess.Write,FileShare.Read,16384,true));
                    errorDetailsWriter.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
                    {
                        id,utc=DateTimeOffset.UtcNow.ToString("O"),taskId=job.View.Id,detail=SoftwareDiagnostics.Redact(detail,8192)
                    }));
                    errorDetailsWriter.Flush();Interlocked.Increment(ref errorDetailsWritten);
                }
            }
            catch(Exception error){LogTerminalFailure(error,"ErrorDetailWriter");}
        }
        requestStages.DetailSink=WriteErrorDetail;
        requestStages.Progress=TouchRow;
        // Per-exit timing, bounded: feeds the ten-second debug snapshots so "which exit is slow"
        // is answered from real requests instead of a separate probe.
        var routeStats=new System.Collections.Concurrent.ConcurrentDictionary<string,long[]>(StringComparer.Ordinal);
        const int MaximumRouteKeys=4096;
        void RecordRoute(string stage,string address,double durationMs,string outcome)
        {
            if(string.IsNullOrEmpty(address))return;
            var key=stage+"|"+address;
            if(routeStats.Count>MaximumRouteKeys)routeStats.Clear();
            var failed=!outcome.StartsWith("Success",StringComparison.Ordinal)&&!outcome.StartsWith("Info",StringComparison.Ordinal);
            RouteTiming.Record(routeStats.GetOrAdd(key,static _=>RouteTiming.Empty()),durationMs,failed);
        }
        requestStages.Observer=async observed=>
        {
            TouchRow(observed.LineNumber);
            var elapsed=(long)(observed.DurationMs*Stopwatch.Frequency/1000d);
            RecordStage(observed.Stage,Stopwatch.GetTimestamp()-elapsed);
            RecordRoute(observed.Stage,observed.ProxyAddress,observed.DurationMs,observed.Outcome);
            if(trace is not null)await trace.Writer.WriteAsync(new(observed.LineNumber,observed.Attempt,DateTimeOffset.UtcNow,observed.Stage,observed.ProxyAddress,observed.Outcome+": "+observed.Detail,false,observed.DurationMs)
                {FailureKind=observed.Outcome,TimeoutSeconds=observed.TimeoutSeconds});
        };
        requestStages.ActivityChanged=(stage,delta)=>
        {
            activeStages.AddOrUpdate(stage,Math.Max(0,delta),(_,current)=>Math.Max(0,current+delta));
            // Display is aggregated by the existing periodic publisher, not on every request.
        };
        var counts = Categories.Select(_=>0L).ToArray();var liveCounts=Categories.Select(_=>0L).ToArray(); long handshakeAttempts = 0, handshakes = 0, devicePreparationFailures=0; long waitTicks = 0, waits = 0; var scheduledMin = int.MaxValue; var scheduledMax = 0; var inFlight = 0; var peak = 0; var reorderPeak = 0; var sha = "";
        lock(sync){job.StallResultQueueCount=()=>output.Reader.CanCount?output.Reader.Count:null;job.StallCounters=()=> (Interlocked.Read(ref producedRows),Interlocked.Read(ref finishedRows),Volatile.Read(ref inFlight));job.LiveStages=activeStages;}
        // Ordered commit accounting. Every claimed row must return exactly one result: otherwise the
        // ordered prefix stops at that physical row and every later finished row stays unwritten.
        long dequeuedRows=0,recoveredRows=0,commitHead=firstRow;
        lock(sync)job.StallDequeued=()=>Interlocked.Read(ref dequeuedRows);
        // A claimed row may legitimately spend a full retry budget plus a device cooldown.
        var rowDeadlineSeconds=options.RowDeadlineSeconds>0?Math.Clamp(options.RowDeadlineSeconds,1,3600):Math.Clamp(options.ProxyTimeoutSeconds*(options.ProxyRetryCount+2)*2+options.DeviceCooldownSeconds+60,120,3600);
        var rowDeadlineTicks=(long)(rowDeadlineSeconds*(double)Stopwatch.Frequency);
        var orderedObservation=new OrderedCommitObservation{HeadRow=firstRow};
        using(workspaceLock.Observe(sync,"AttachOrderedObservation"))job.StallOrderedCounters=()=>orderedObservation.Capture(job.View.RowsCommitted,rowDeadlineSeconds,head=>pendingRows.TryGetValue(head,out var at)?at:null,job.CheckpointObservation.Capture());
        Func<string,StallWorkSnapshot> liveSidebandCapture=id=>
        {
            if(job.Owner!="self"||(id.Length!=0&&id!=job.View.Id))return new(){WorkspaceLock=workspaceLock.Capture()};
            var view=job.View;var ordered=job.StallOrderedCounters?.Invoke();return new StallWorkSnapshot{HeadRequestsRow=ordered?.NextPhysicalRow??0,HeadRequests=requestStages.CaptureHeadRequests(ordered?.NextPhysicalRow??0),OutputChannelCount=job.StallResultQueueCount?.Invoke(),UsesDevices=view.UseDevicePool,UsesProxy=view.ProxyFlow,DeviceIdle=view.DeviceIdle,DeviceLeased=view.DeviceLeased,DeviceRegistering=view.DeviceRegistering,ProxyAvailable=view.ProxyPoolAvailable,ProxyUsable=view.ProxyPoolUsable,ProxyCooling=view.ProxyPoolCooling,Availability="SidebandAggregate",State=job.Finalizing?"Saving":view.State,Paused=view.Paused,Stopping=view.Stopping,RowsRead=Interlocked.Read(ref producedRows),RowsFinished=Interlocked.Read(ref finishedRows),RowsCommitted=view.RowsCommitted,ResultsAwaitingCommit=Math.Max(0,Interlocked.Read(ref finishedRows)-view.RowsCommitted),InFlight=Volatile.Read(ref inFlight),Concurrency=view.Concurrency,WorkspaceLock=workspaceLock.Capture(),OrderedCommit=ordered,Requests=requestStages.CaptureRequestTotals()};
        };
        Volatile.Write(ref sidebandCapture,liveSidebandCapture);
        Task runningCheckpoint=Task.CompletedTask;
        var heapPeak = GC.GetTotalMemory(false); long wsPeak = 0; double cpuPeak = 0, lastCpu = initialCpu; long lastSample = 0;
        var lastCommit = 0L;
        var rate=new CompletionRateWindow();using var rateStop=CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task PublishSpeedAsync()
        {
            try
            {
                while(true)
                {
                    long wait;lock(sync)wait=Math.Clamp(1000-(clock.ElapsedMilliseconds-rate.SampleAtMs),1,1000);
                    await Task.Delay((int)wait,rateStop.Token);
                    PublishPool();
                    lock(sync)
                    {
                        if(job.View.State!="Running")return;
                        if(job.View.Paused){job.View=job.View with{CurrentRowsPerSecond=0};continue;}
                        if(rate.TrySample(clock.ElapsedMilliseconds,Interlocked.Read(ref finishedRows)-baseRows))job.View=job.View with{CurrentRowsPerSecond=rate.Current,CurrentSpeedSampleMs=rate.SampleAtMs,CurrentSpeedWindowMs=rate.WindowMs,CurrentSpeedSampleRows=baseRows+rate.SampleRows};
                    }
                }
            }
            catch(OperationCanceledException)when(rateStop.IsCancellationRequested){}
        }
        var speedPublisher=PublishSpeedAsync();
        var debugSnapshotsWritten=0;
        async Task DebugSnapshotsAsync()
        {
            if(!options.DebugMode)return;
            StreamWriter? writer=null;
            try
            {
                writer=new StreamWriter(new FileStream(Path.Combine(job.Folder,"debug-snapshots.jsonl"),FileMode.Create,FileAccess.Write,FileShare.Read,65536,true))
                    {AutoFlush=true};
                var previousStages=new Dictionary<string,long[]>(StringComparer.Ordinal);
                var previousRoutes=new Dictionary<string,long[]>(StringComparer.Ordinal);
                var lastCommitted=Interlocked.Read(ref committed);
                while(!rateStop.IsCancellationRequested)
                {
                    // ~10 s with jitter so thousands of workers do not line up on one instant.
                    await Task.Delay(9000+Random.Shared.Next(0,2000),rateStop.Token).ConfigureAwait(false);
                    var view=job.View;var pool=job.Devices?.Snapshot();var committedNow=Interlocked.Read(ref committed);
                    var stages=new List<StageDelta>();
                    foreach(var item in stageMetrics)
                    {
                        var key=item.Key;var now=item.Value;
                        var count=Interlocked.Read(ref now[0]);var ticks=Interlocked.Read(ref now[1]);var maxTicks=Interlocked.Read(ref now[2]);
                        var hadCount=previousStages.TryGetValue(key,out var before)?Interlocked.Read(ref before![0]):0;
                        var hadTicks=before is null?0:Interlocked.Read(ref before[1]);
                        var deltaCount=count-hadCount;var deltaTicks=ticks-hadTicks;
                        previousStages[key]=new[]{count,ticks,maxTicks};
                        if(deltaCount<=0)continue;
                        stages.Add(new StageDelta(key,(int)deltaCount,Math.Round(deltaTicks*1000d/Stopwatch.Frequency/deltaCount,1),Math.Round(maxTicks*1000d/Stopwatch.Frequency,1)));
                    }
                    // Milliseconds in, milliseconds out: the helper owns the arithmetic.
                    var slowest=RouteTiming.Collapse(previousRoutes,routeStats,5);
                    var line=System.Text.Json.JsonSerializer.Serialize(new
                    {
                        atSec=(int)(clock.ElapsedMilliseconds/1000),
                        utc=DateTimeOffset.UtcNow.ToString("O"),
                        state=view.State,
                        inFlight=view.InFlight,peakInFlight=view.PeakInFlight,concurrency=view.Concurrency,
                        rowsRead=view.RowsRead,rowsFinished=view.RowsFinished,rowsCommitted=view.RowsCommitted,
                        rowsRecovered=view.RowsRecovered,rowsPerSecond=Math.Round(view.RowsPerSecond,1),
                        committedThisWindow=committedNow-lastCommitted,
                        cpuPercent=Math.Round(view.CpuAveragePercent,1),workingSetMb=Math.Round(view.WorkingSetBytes/1048576d,1),
                        gcHeapMb=Math.Round(GC.GetTotalMemory(false)/1048576d,1),threads=Process.GetCurrentProcess().Threads.Count,
                        device=pool is null?null:new{identities=IdentityCount(),idle=pool.Idle,leased=pool.Leased,registering=pool.Registering,registered=view.DevicesRegistered,reused=view.DevicesReused,retired=view.DevicesRetired,preparationFailures=view.DevicePreparationFailures,usesStarted=view.DeviceUsesStarted},
                        proxy=new{available=view.ProxyPoolAvailable,usable=view.ProxyPoolUsable,expired=view.ProxyPoolExpired,evicted=view.ProxyPoolEvicted,cooling=view.ProxyPoolCooling,refills=view.ProxyPoolRefills,nodes=view.ProxyNodeCount,activeNodes=view.ProxyActiveNodeCount,entryFailures=view.ProxyEntryFailures,handshakeAttempts=View_ProxyHandshakeAttempts(job),handshakeSucceeded=View_ProxyHandshakeSucceeded(job),slotsMin=view.ProxySlotsPerNodeMin,slotsMax=view.ProxySlotsPerNodeMax},
                        activeStages=activeStages.ToArray(),
                        // Typed records: reflection on anonymous types was a null-deref waiting to happen.
                        stages=stages.OrderByDescending(item=>item.AverageMs).ToArray(),
                        slowestExits=slowest
                    });
                    await writer.WriteLineAsync(line).ConfigureAwait(false);
                    lastCommitted=committedNow;debugSnapshotsWritten++;
                }
            }
            catch(OperationCanceledException){}
            catch(Exception error){LogTerminalFailure(error,"DebugSnapshots");}
            finally{if(writer is not null)await writer.DisposeAsync().ConfigureAwait(false);}
        }
        static long View_ProxyHandshakeAttempts(Job job)=>job.View.ProxyHandshakeAttempts;
        static long View_ProxyHandshakeSucceeded(Job job)=>job.View.ProxyHandshakeSucceeded;
        var debugSnapshotLoop=DebugSnapshotsAsync();
        void PublishReadRows()
        {
            lock(sync)if(job.View.State=="Running")job.View=job.View with{RowsRead=Math.Max(job.View.RowsRead??0,Math.Max(job.View.RowsCommitted,Math.Min(Interlocked.Read(ref producedRows),job.View.RowsCommitted+capacity)))};
            PublishPreflightProgress();
        }
        // Collapse the per-second pool samples into five-second buckets: max leased and max
        // "preparing" plus the preparation-failure delta of that window.
        static object[] Bucketize((int AtSec,int Leased,int Idle,int Registering,long PreparationFailures)[] samples)
        {
            var buckets=new List<object>();
            foreach(var bucket in samples.GroupBy(x=>x.AtSec/5)){
                var items=bucket.ToArray();
                buckets.Add(new{
                    atSec=bucket.Key*5,
                    leasedMax=items.Max(x=>x.Leased),
                    idleMax=items.Max(x=>x.Idle),
                    preparingMax=items.Max(x=>x.Registering),
                    preparingSeconds=items.Count(x=>x.Registering>0),
                    failures=items[^1].PreparationFailures-items[0].PreparationFailures
                });
            }
            return buckets.ToArray();
        }
        void WriteTerminalDiagnostics(string state, string error,Exception? terminalError)
        {
            var path = Path.Combine(job.Folder, "task-diagnostics.json");
            var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                var stages = stageMetrics.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => new
                {
                    stage = item.Key,
                    count = Volatile.Read(ref item.Value[0]),
                    totalMs = Volatile.Read(ref item.Value[1]) * 1000d / Stopwatch.Frequency,
                    averageMs = Volatile.Read(ref item.Value[0]) == 0 ? 0 : Volatile.Read(ref item.Value[1]) * 1000d / Stopwatch.Frequency / Volatile.Read(ref item.Value[0]),
                    maxMs = Volatile.Read(ref item.Value[2]) * 1000d / Stopwatch.Frequency
                }).ToArray();
                var payload = new
                {
                    version = 2,
                    generatedUtc = DateTimeOffset.UtcNow.ToString("O"),
                    taskId = job.View.Id,
                    state,
                    error,
                    exceptionType=terminalError?.GetType().Name??"",
                    exceptionMessage=terminalError is null?"":SafeTerminalMessage(terminalError),
                    cancelledByUser = job.StopRequested?.IsCancellationRequested == true,
                    cancelledByHost = job.Cancellation?.IsCancellationRequested == true,
                    terminationOrigin=Volatile.Read(ref terminalFailure)?.Origin??"",
                    exceptionChain=terminalError is null?"":SoftwareDiagnostics.Redact(terminalError.ToString(),16384),
                    earlierPreparationIssue=registrationTimeout is null?"":SafeTerminalMessage(registrationTimeout),
                    errorsLogWriteFailure=errorLogWriteFailure,
                    elapsedMs = baseElapsed + (long)clock.Elapsed.TotalMilliseconds,
                    rowsRead = Interlocked.Read(ref producedRows),
                    rowsFinished = Interlocked.Read(ref finishedRows),
                    rowsDequeued = Interlocked.Read(ref dequeuedRows),
                    rowsCommitted = rows,
                    rowsReturnedUncommitted = Math.Max(0, Interlocked.Read(ref finishedRows) - rows),
                    rowsRecovered = Interlocked.Read(ref recoveredRows),
                    rowCommitHead = Interlocked.Read(ref commitHead),
                    resultPendingRows = pendingRows.Count,
                    rowDeadlineSeconds,
                    inFlight = Volatile.Read(ref inFlight),
                    peakInFlight = Volatile.Read(ref peak),
                    proxyHandshakeAttempts = Interlocked.Read(ref handshakeAttempts),
                    proxyHandshakeSucceeded = Interlocked.Read(ref handshakes),
                    devicesRegistered = job.View.DevicesRegistered,
                    devicePreparationFailures = Interlocked.Read(ref devicePreparationFailures),
                    deviceCleanupFailures = Math.Max(0,(job.Devices?.Snapshot().CleanupFailures??0)-(job.DeviceBaseline?.CleanupFailures??0)),
                    deviceUsesStarted = Interlocked.Read(ref job.DeviceUses),
                    stages,
                    debug = options.DebugMode ? new{snapshots="debug-snapshots.jsonl",snapshotsWritten=Volatile.Read(ref debugSnapshotsWritten),traces="attempts.jsonl",errorDetails="error-details.jsonl",errorDetailsWritten=Interlocked.Read(ref errorDetailsWritten)} : null,
                    errorDetailsWrittenTotal = Interlocked.Read(ref errorDetailsWritten),
                    devicePool = job.Devices is null ? null : new
                    {
                        identities = IdentityCount(),
                        samples = Bucketize(poolTimeline.Select(x => x).ToArray())
                    }
                };
                var json = System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(temporary, json, new UTF8Encoding(false));
                File.Move(temporary, path, true);
            }
            catch (Exception diagnosticError) when (diagnosticError is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                try { File.WriteAllText(Path.Combine(job.Folder, "task-diagnostics-error.txt"), diagnosticError.GetType().Name, new UTF8Encoding(false)); } catch { }
            }
            finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch { } }
        }
        void Commit(string state, string error = "",Exception? terminalError=null)
        {
            using var observedCommit=orderedObservation.Measure(6);
            if(state=="Running")
            {
                if(Volatile.Read(ref job.PersistenceFailure) is { } persistenceError)throw new IOException("任务检查点保存失败。",persistenceError);
                if(runningCheckpoint.IsCompleted)runningCheckpoint.GetAwaiter().GetResult();
            }
            var start = Stopwatch.GetTimestamp();
            using(orderedObservation.Measure(7))
            {
                sqlResults?.Flush();
                using(orderedObservation.Measure(13)){evidenceStore?.Flush();}
                using(orderedObservation.Measure(14)){deviceIndex?.Flush();}
                using(orderedObservation.Measure(15)){durationIndex?.Flush();}
                using(orderedObservation.Measure(16)){srpComputeIndex?.Flush();}
                using(orderedObservation.Measure(17)){records?.Flush();}
                using(orderedObservation.Measure(18)){foreach(var f in categoryStreams)f.Flush();}
            }
            commitTicks += Stopwatch.GetTimestamp() - start;
            var observedProcess=orderedObservation.Measure(8);
            process.Refresh(); var cpu = process.TotalProcessorTime.TotalMilliseconds; var elapsed = clock.Elapsed.TotalMilliseconds; var sampleMs = elapsed - lastSample;
            var current = sampleMs > 0 ? (cpu - lastCpu) / sampleMs / Environment.ProcessorCount * 100 : 0;
            if (sampleMs >= 250) { cpuPeak = Math.Max(cpuPeak, current); lastCpu = cpu; lastSample = (long)elapsed; }
            var workingSet=process.WorkingSet64;heapPeak = Math.Max(heapPeak, GC.GetTotalMemory(false)); wsPeak = Math.Max(wsPeak, workingSet);
            observedProcess.Dispose();
            PublishPool();
            var rebuildFromRow=accountSuccess?.RebuildFromRow(rows)??rows+1;
            using(workspaceLock.Observe(sync,"Commit.PublishView"))
            {
                if(state!="Running"&&!job.Finalizing)job.FinalizingSpeed=job.View.CurrentRowsPerSecond;
                job.Finalizing=state!="Running";
                var returned=Math.Max(rows,Interlocked.Read(ref finishedRows));
                job.View = job.View with { State = state,Paused=state=="Running"&&job.PauseSignal is not null,Stopping=state=="Running"&&job.StopRequested?.IsCancellationRequested==true, Error = error, BytesRead = committed, RowsCommitted = rows,RowsFinished=returned,RowsClaimed=Interlocked.Read(ref dequeuedRows),ResultsAwaitingCommit=Math.Max(0,returned-rows),RowsRecovered=Interlocked.Read(ref recoveredRows),AccountsSkipped=Interlocked.Read(ref accountsSkipped), AccountSuccessRebuildFromRow=rebuildFromRow, RowsRead=Math.Max(rows,Interlocked.Read(ref producedRows)), TotalRows = state == "Completed" ? rows : job.View.TotalRows,
                    Counts = Categories.Select((c, i) => (c, i)).ToDictionary(p => p.c, p => state=="Running"?Volatile.Read(ref liveCounts[p.i]):counts[p.i]), Sha256 = state == "Completed" ? sha : "",
                    ElapsedMs = (long)elapsed,ChecksumScope="FullSource", ReadMs = Interlocked.Read(ref readTicks) * 1000d / Stopwatch.Frequency,
                    ScanMs = Interlocked.Read(ref scanTicks) * 1000d / Stopwatch.Frequency, CommitMs = commitTicks * 1000d / Stopwatch.Frequency,
                    CurrentRowsPerSecond = state=="Running"?rate.Current:0,CurrentSpeedSampleMs=rate.SampleAtMs,CurrentSpeedWindowMs=rate.WindowMs,CurrentSpeedSampleRows=baseRows+rate.SampleRows, RowsPerSecond = baseElapsed+elapsed > 0 ? returned * 1000 / (baseElapsed+elapsed) : 0, MiBPerSecond = baseElapsed+elapsed > 0 ? committed / 1048576d * 1000 / (baseElapsed+elapsed) : 0,
                    PeakManagedBytes = heapPeak, WorkingSetBytes = workingSet, PeakWorkingSetBytes = wsPeak, ResultIndexBytes = rows * (40+(options.UseDevicePool?12:0)+(job.View.VerificationEvidenceVersion>0?8:0)+(job.View.VerificationDurationVersion>0?4:0)+(job.View.SrpComputeDurationVersion>0?4:0)),
                    ProxyHandshakeAttempts = Interlocked.Read(ref handshakeAttempts), ProxyHandshakeSucceeded = Interlocked.Read(ref handshakes),DevicePreparationFailures=Interlocked.Read(ref devicePreparationFailures), InFlight = Volatile.Read(ref inFlight), PeakInFlight = Volatile.Read(ref peak),ActiveStages=state=="Running"?ActiveStageSnapshot():new(), ReorderPeak = reorderPeak,
                    ScheduledDelayMinMs = scheduledMin == int.MaxValue ? 0 : scheduledMin, ScheduledDelayMaxMs = scheduledMax,
                    MeanObservedWaitMs = Interlocked.Read(ref waits) > 0 ? Interlocked.Read(ref waitTicks) * 1000d / Stopwatch.Frequency / Interlocked.Read(ref waits) : 0,
                    DeferredTimeoutsQueued=Interlocked.Read(ref deferredQueued),DeferredRetriesCompleted=Interlocked.Read(ref deferredCompleted),DeferredRetriesResolved=Interlocked.Read(ref deferredResolved),DeferredRetryPhase=deferredPhase,
                    CpuTotalMs = cpu - initialCpu, CpuCurrentPercent = current, CpuAveragePercent = elapsed > 0 ? (cpu - initialCpu) / elapsed / Environment.ProcessorCount * 100 : 0,
                    CpuPeakPercent = cpuPeak, EffectiveCpuCores = elapsed > 0 ? (cpu - initialCpu) / elapsed : 0, ProcessThreads = initialProcessThreads };
                // Always keep one bounded terminal report. Debug mode only controls
                // high-volume per-attempt traces; failures must remain diagnosable.
                job.DurableCounts=Categories.Select((category,index)=>(category,index)).ToDictionary(p=>p.category,p=>counts[p.index]);
                job.View=job.View with{PreviewContentVersion=sqlResults?.ContentVersion??0};
                Interlocked.Exchange(ref orderedObservation.PublishedAt,Stopwatch.GetTimestamp());

            }
            if(state!="Running")WriteTerminalDiagnostics(state,error,terminalError);
            using(orderedObservation.Measure(9))
            {
                // At most one unacknowledged running snapshot. The writer still
                // serializes versions; terminal save always queues and awaits the
                // newest durable prefix before clearing live rows/releasing admission.
                if(state=="Running")
                {
                    if(runningCheckpoint.IsCompleted)runningCheckpoint=QueueSave(job,periodic:true);
                }
                else Save(job);
            }
            if(state!="Running"){lock(sync){job.LiveResults.Clear();job.LiveResults.TrimExcess();job.LiveByCategory.Clear();job.LiveByCategory.TrimExcess();ReleaseSimulationGate(job);gateReleased=true;job.Finalizing=false;}}
            lastCommit = clock.ElapsedMilliseconds;
            if (state == "Running" && new DriveInfo(Path.GetPathRoot(job.Folder)!).AvailableFreeSpace < 1024L * 1024 * 1024) throw new IOException("Disk low-water stop.");
        }
        async Task Produce()
        {
            try
            {
                using var accountKeys=options.SkipAfterAccountSuccess?new AccountKeyReader():null;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); var strict = new UTF8Encoding(false, true);
                var block = new byte[1024 * 1024]; var line = new byte[MaximumLineBytes]; long position = 0, offset = 0, length = 0, number = 0; var cr = false;
                async ValueTask Finish(int delimiter)
                {
                    var status = length > MaximumLineBytes ? 3 : length == 0 ? 1 : 0;
                    if (status == 0 && options.ValidateRowFormat)
                    {
                        var skip = number == 0 && length >= 3 && line[0] == 239 && line[1] == 187 && line[2] == 191 ? 3 : 0;
                        try
                        {
                            strict.GetCharCount(line, skip, (int)length - skip);
                            if (length == skip) status = 1;
                            else if (!AccountPasswordFormat.TrySplit(line.AsSpan(skip,(int)length-skip),out _,out _)) status = 6;
                        }
                        catch (DecoderFallbackException) { status = 2; }
                    }
                    var physicalRow=++number;
                    if(physicalRow<firstRow){offset=position;length=0;if((physicalRow&1023)==0)await Task.Yield();return;}
                    await WaitForResumeAsync(job,dispatchToken);await window.WaitAsync(dispatchToken);
                    var accountKey=accountKeys is not null&&status==0?accountKeys.Read(line.AsSpan(0,(int)length),physicalRow==1):null;
                    await input.Writer.WriteAsync(new(physicalRow, offset, length, length + delimiter, status,AccountKey:accountKey), dispatchToken);
                    var produced=Interlocked.Increment(ref producedRows);
                    if(produced-baseRows>=LoadChunkRows)initialBatchReady.TrySetResult();
                    if((produced-baseRows)%256==0||window.CurrentCount==0)PublishReadRows();
                    offset = position; length = 0;
                    if((physicalRow&1023)==0)await Task.Yield(); // Bound long synchronous read-ahead slices; no pool/workspace lock held.
                }
                VerifySource(job);
                using var source = new FileStream(job.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, block.Length, FileOptions.SequentialScan);
                while (true)
                {
                    dispatchToken.ThrowIfCancellationRequested(); await Task.Yield(); var stamp = Stopwatch.GetTimestamp(); var n = source.Read(block); Interlocked.Add(ref readTicks, Stopwatch.GetTimestamp() - stamp);
                    if (n == 0) break;
                    if (position == 0 && n >= 2 && (block[0] == 255 && block[1] == 254 || block[0] == 254 && block[1] == 255 || n >= 4 && block[0] == 0 && block[1] == 0 && block[2] == 254 && block[3] == 255)) throw new InvalidDataException("UTF8 only.");
                    if(baseBytes==0)hash.AppendData(block, 0, n); var index = 0;
                    while (index < n)
                    {
                        if (cr) { var lf = block[index] == 10; if (lf) { index++; position++; } await Finish(lf ? 2 : 1); cr = false; if (index == n) break; }
                        stamp = Stopwatch.GetTimestamp();
                        var split = block.AsSpan(index, n - index).IndexOfAny((byte)13, (byte)10); var take = split < 0 ? n - index : split;
                        var copy = (int)Math.Min(take, Math.Max(0, MaximumLineBytes - length)); if (copy > 0) block.AsSpan(index, copy).CopyTo(line.AsSpan((int)length));
                        length += take; index += take; position += take;
                        Interlocked.Add(ref scanTicks, Stopwatch.GetTimestamp() - stamp);
                        if (index < n) { var ch = block[index++]; position++; if (ch == 13) cr = true; else await Finish(1); }
                    }
                }
                if (cr) await Finish(1); else if (length > 0) await Finish(0);
                VerifySource(job); sha = baseBytes==0?Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant():"";
                if(number<firstRow)throw new InvalidOperationException(number==0
                    ?"数据文件没有可验证的账号行，请检查TXT内容。"
                    :$"开始位置第 {firstRow:N0} 个超过文件总数 {number:N0} 个；请填写 0 或 1–{number:N0}。");
                lock(sync)job.View=job.View with{RowsRead=producedRows,TotalRows=producedRows};
                PublishReadRows(); input.Writer.TryComplete();initialBatchReady.TrySetResult();
            }
            catch(OperationCanceledException)when(job.StopRequested.IsCancellationRequested&&!token.IsCancellationRequested)
            {
                input.Writer.TryComplete();initialBatchReady.TrySetResult();PublishReadRows();
            }
            catch (Exception e) { sourceFailure=e;AbortTask(e,"SourceReader");input.Writer.TryComplete(e);initialBatchReady.TrySetException(e);throw; }
        }
        MockLine Skip(MockLine item)
        {
            Interlocked.Increment(ref accountsSkipped);
            return item with{Status=Array.IndexOf(Categories,"Skipped"),Reason=0,ProxyIndex=-1,DeviceIndex=0,DeviceUsed=0,DeviceLimit=0,Evidence=AccountAlreadySucceeded};
        }
        async Task<DevicePool.Lease?> PrepareDevice(int slot,string proxyAddress,CancellationToken? scopedToken=null)
        {
            if(job.Devices is null)return null;
            var prepareToken=scopedToken??token;
            using var traceScope=requestStages.BeginScope(0,1,proxyAddress);
            var started=Stopwatch.GetTimestamp();
            try
            {
                return await job.Devices.RentAsync(new(job.Owner,job.View.Id,slot,requestStages,proxyAddress,options.PublicHeadersThroughProxy,options.PublicHeaderReuse,
                    ProvisionThroughProxy:options.GatewayMode),options.DeviceMaxUses,prepareToken);
            }
            finally{RecordStage("DevicePrepare",started);RecordStage("DevicePoolWarmup",started);PublishPool();}
        }
        void ReportDevicePreparationFailure(RequestStageTimeoutException timeout)
        {
            Interlocked.CompareExchange(ref registrationTimeout,timeout,null);
            var failed=Interlocked.Increment(ref devicePreparationFailures);
            lock(sync)if(job.View.State=="Running")job.View=job.View with{DevicePreparationFailures=failed,LatestIssue="设备/公共头准备重试中（当前 Worker 自动重试，任务继续）："+SafeTerminalMessage(timeout)};
        }
        async Task<ExpiringProxyPool.Lease?> AcquireVerifiedProxyAsync(long row,int attempt,string reason,CancellationToken? scopedToken=null,string? excludeAddress=null,IReadOnlySet<string>? excludeAddresses=null)
        {
            var routeToken=scopedToken??token;
            if(!options.UseProxyFlow)return null;
            Exception? last=null;
            for(var transportAttempt=0;transportAttempt<=options.ProxyRetryCount;transportAttempt++)
            {
                ExpiringProxyPool.Lease? route=null;TcpClient? probe=null;var stage="AcquireProxy";var started=Stopwatch.GetTimestamp();
                try
                {
                    using var acquireBudget=CancellationTokenSource.CreateLinkedTokenSource(routeToken);acquireBudget.CancelAfter(TimeSpan.FromSeconds(Math.Max(options.ProxyTimeoutSeconds,17)));
                    do{route=await job.LivePool!.AcquireAsync(acquireBudget.Token,job.Refill is not null,excludeAddress,excludeAddresses);if(route.Valid)break;route.Dispose();route=null;}while(true);
                    stage="TCPConnect";
                    // 网关模式没有"死条目"：省掉 TCP+SOCKS5 问候探测（每账号 0.45–0.8 秒）。
                    if(!options.GatewayMode)
                        probe=await OpenMockProxyAsync(route.Value.Address,options.ProxyTimeoutSeconds,0,routeToken,()=>Interlocked.Increment(ref handshakeAttempts),()=>Interlocked.Increment(ref handshakes),value=>stage=value);
                    if(trace is not null)await trace.Writer.WriteAsync(new(row,attempt,DateTimeOffset.UtcNow,"ProxyBound",route.Value.Address,reason,false,Stopwatch.GetElapsedTime(started).TotalMilliseconds),CancellationToken.None);
                    return route;
                }
                catch(Exception error)when(!routeToken.IsCancellationRequested&&error is SocketException or IOException or InvalidDataException or OperationCanceledException)
                {
                    last=error;Interlocked.Increment(ref proxyEntryFailures);
                    if(trace is not null)await trace.Writer.WriteAsync(new(row,attempt,DateTimeOffset.UtcNow,stage,route?.Value.Address??"",RequestStageRunner.SafeReason(error),transportAttempt<options.ProxyRetryCount,Stopwatch.GetElapsedTime(started).TotalMilliseconds){FailureKind=error is OperationCanceledException?"Timeout":error.GetType().Name,TimeoutSeconds=stage=="AcquireProxy"?Math.Max(options.ProxyTimeoutSeconds,17):options.ProxyTimeoutSeconds},CancellationToken.None);
                    if(route is not null)
                    {
                        if(!options.GatewayMode)job.LivePool!.Evict(route);
                        try{if(verifier is IAccountVerifierSessionFactory f&&f.CreateSession() is Node.Engine.Verification.IRouteRotator r)r.RotateRoute();}catch{}
                        route.Dispose();
                    }
                }
                finally{probe?.Dispose();RecordStage("ProxyTransport",started);}
            }
            throw new IOException("代理池中没有可用的 SOCKS5 入口。",last);
        }
        async Task Worker(int slot,DevicePool.Lease? prepared,ExpiringProxyPool.Lease? workerProxy,RequestStageTimeoutException? preparedTimeout=null)
        {
            using var workerDiagnosticScope=requestStages.BeginWorkerScope(slot);
            DevicePool.Lease? held=prepared;var deviceCatalogId=0;var workerProxyAddress=workerProxy?.Value.Address??"";var pendingRegistrationTimeout=preparedTimeout;
            // 会话按 worker 槽位命名：3000 个 worker = 3000 个固定粘性会话（各自的出口 IP）。
            var verifierSession=(verifier as IAccountVerifierSessionFactory)?.CreateSession(slot);
            var accountPreparation=verifierSession as IAccountVerifierPreparation??verifier as IAccountVerifierPreparation;
            var workerProxyUses=0;var rotateWorkerProxy=false;
            MockLine? claimed=null;
            async Task<string> FreshPreparationProxy(CancellationToken ct)
            {
                // Pause is an admission gate only. Once this worker has claimed an account,
                // every preparation/retry stage must run to a durable result.
                if(claimed is null)await WaitForResumeAsync(job,ct);
                if(options.UseProxyFlow&&(workerProxy is null||!workerProxy.CanStartAccount))
                {
                    workerProxy?.Dispose();workerProxy=null;
                    workerProxy=await AcquireVerifiedProxyAsync(0,1,"PreparationReady",ct);
                }
                workerProxyAddress=workerProxy?.Value.Address??"";return workerProxyAddress;
            }
            async ValueTask ReleaseDevice()
            {
                var released=held;var catalog=deviceCatalogId;held=null;deviceCatalogId=0;if(released is null)return;
                try{if(catalog>0)await deviceCatalogue!.UpdateAsync(catalog,released.Used);}finally{await released.DisposeAsync();}
            }
            async Task AlignDeviceRoute(long row,int attempt,CancellationToken ct)
            {
                if(held?.Device.State is not IProxyBoundDevice bound||!bound.PublicHeadersThroughProxy||
                    string.Equals(bound.ProxyAddress,workerProxyAddress,StringComparison.OrdinalIgnoreCase))return;
                using var traceScope=requestStages.BeginScope(row,attempt,workerProxyAddress);
                await registrar.MoveProxyAsync(held.Device,workerProxyAddress,requestStages,ct);
            }
            async Task RegisterReplacementDevice(long row=0,int attempt=1)
            {
                if(job.Devices is null)return;
                using var traceScope=requestStages.BeginScope(row,attempt,workerProxyAddress);
                held=await job.Devices.RentAsync(new(job.Owner,job.View.Id,slot,requestStages,workerProxyAddress,options.PublicHeadersThroughProxy,options.PublicHeaderReuse,FreshPreparationProxy,
                    ProvisionThroughProxy:options.GatewayMode),options.DeviceMaxUses,token);
                await AlignDeviceRoute(row,attempt,token);
                deviceCatalogId=await deviceCatalogue!.RegisterAsync(held.Device,held.Used,options.DeviceMaxUses,token);
            }
            async Task<(RequestStageTimeoutException? Error,int Count)> EnsureDeviceForRow(long row,RequestStageTimeoutException? initial,CancellationToken preparingToken)
            {
                if(job.Devices is null)return (null,0);
                var last=initial;var timeoutCount=initial is null?0:1;var firstAttempt=initial is null?0:1;
                for(var attempt=firstAttempt;attempt<=options.ProxyRetryCount;attempt++)
                {
                    var deviceStarted=Stopwatch.GetTimestamp();
                    try
                    {
                        if(options.UseProxyFlow&&workerProxy is null)
                        {
                            workerProxy=await AcquireVerifiedProxyAsync(row,attempt+1,"RegistrationRetry",preparingToken);
                            workerProxyAddress=workerProxy?.Value.Address??"";
                        }
                        await ReleaseDevice();
                        using var traceScope=requestStages.BeginScope(row,attempt+1,workerProxyAddress);
                        held=await job.Devices.RentAsync(new(job.Owner,job.View.Id,slot,requestStages,workerProxyAddress,options.PublicHeadersThroughProxy,options.PublicHeaderReuse,FreshPreparationProxy,Transport:verifierSession as IAccountVerifierTransport,
                            ProvisionThroughProxy:options.GatewayMode),options.DeviceMaxUses,preparingToken);
                        await AlignDeviceRoute(row,attempt+1,preparingToken);
                        deviceCatalogId=await deviceCatalogue!.RegisterAsync(held.Device,held.Used,options.DeviceMaxUses,preparingToken);
                        if(workerProxy is not null)job.LivePool!.ReportPreparationSuccess(workerProxy);
                        if(trace is not null)
                        {
                            // Successful rentals are traced too: without them the debug log only shows
                            // failures, and "设备准备" time cannot be attributed per device.
                            // Pooled = handed back from the idle queue (no registrar call, no header
                            // fetch); Registered = went through the registrar (identity may still be reused).
                            var source=held.Reused?"Pooled":"Registered";
                            await trace.Writer.WriteAsync(new(row,attempt+1,DateTimeOffset.UtcNow,"设备领取",workerProxyAddress,source,false,Stopwatch.GetElapsedTime(deviceStarted).TotalMilliseconds)
                                {DeviceId=held.Device.Id,DeviceModel=held.Device.Model,DeviceOsVersion=held.Device.OsVersion,TimeoutSeconds=options.ProxyTimeoutSeconds},CancellationToken.None);
                        }
                        return (null,timeoutCount);
                    }
                    catch(RequestStageTimeoutException error)when(!preparingToken.IsCancellationRequested)
                    {
                        last=error;timeoutCount++;ReportDevicePreparationFailure(error);
                        var retireRoute=options.PublicHeadersThroughProxy&&workerProxy is not null&&ReportPreparationRouteFailure(workerProxy,error);
                        if(trace is not null)await trace.Writer.WriteAsync(new(row,attempt+1,DateTimeOffset.UtcNow,"DeviceRegistration",workerProxy?.Value.Address??"","STAGE_TIMEOUT",attempt<options.ProxyRetryCount,Stopwatch.GetElapsedTime(deviceStarted).TotalMilliseconds),CancellationToken.None);
                        if(attempt>=options.ProxyRetryCount)return (last,timeoutCount);
                        // Retry this registration on the same route. Three consecutive
                        // preparation failures retire the route; the next loop acquires another.
                        if(retireRoute&&workerProxy is not null){workerProxy.Dispose();workerProxy=null;workerProxyAddress="";}
                    }
                    finally{RecordStage("DeviceLease",deviceStarted);PublishPool();}
                }
                return (last,timeoutCount);
            }
            async Task RotateProxyAsync(long row,int attempt,string reason,bool removePrevious=true,bool refreshHeaders=false,bool deferPrevious=false,CancellationToken? scopedToken=null)
            {
                // 网关模式只有一条入口：不重新领取（排除自己会导致"没有可用入口"），
                // 只换代次——新连接 + 新会话 = 网关分配的新 IP，租约继续用。
                if(options.GatewayMode)
                {
                    if(verifierSession is Node.Engine.Verification.IRouteRotator gatewayRotator)gatewayRotator.RotateRoute();
                    workerProxyUses=0;rotateWorkerProxy=false;return;
                }
                var rotateToken=scopedToken??token;var previous=workerProxy;ExpiringProxyPool.Lease? replacement=null;
                if(previous is not null&&removePrevious){Interlocked.Increment(ref proxyEntryFailures);job.LivePool!.Evict(previous);previous.Dispose();workerProxy=null;}
                workerProxyUses=0;rotateWorkerProxy=false;
                if(previous is not null&&!removePrevious)
                {
                    if(deferPrevious)job.LivePool!.Defer(previous);
                    replacement=await AcquireVerifiedProxyAsync(row,attempt,reason,scopedToken:rotateToken,excludeAddress:previous.Value.Address);
                    previous.Dispose();workerProxy=replacement;
                }
                else workerProxy=await AcquireVerifiedProxyAsync(row,attempt,reason,scopedToken:rotateToken);
                workerProxyAddress=workerProxy?.Value.Address??"";
                if(held is null)return;
                // Device identity is never deleted by a route/header result. DevicePool
                // deletes it only after DeviceMaxUses is reached and the account finishes.
                if(options.PublicHeadersThroughProxy)
                {
                    try
                    {
                        using var traceScope=requestStages.BeginScope(row,attempt,workerProxyAddress);
                        if(refreshHeaders)await registrar.RebindProxyAsync(held.Device,workerProxyAddress,requestStages,rotateToken,verifierSession as IAccountVerifierTransport);
                        else await registrar.MoveProxyAsync(held.Device,workerProxyAddress,requestStages,rotateToken);
                        if(refreshHeaders&&workerProxy is not null)job.LivePool!.ReportPreparationSuccess(workerProxy);
                    }
                    catch
                    {
                        // A single worker cannot delete an entry. It reports one health failure;
                        // only the pool's shared consecutive-failure threshold retires it.
                        var failed=workerProxy;workerProxy=null;workerProxyAddress="";
                        if(failed is not null&&options.GatewayMode)
                        {
                            if(verifierSession is Node.Engine.Verification.IRouteRotator gatewayRotator)gatewayRotator.RotateRoute();
                            failed.Dispose();
                        }
                        else if(failed is not null)
                        {
                            if(job.LivePool!.ReportPreparationFailure(failed))Interlocked.Increment(ref proxyEntryFailures);
                            else job.LivePool.Defer(failed);
                            failed.Dispose();
                        }
                        throw;
                    }
                }
            }
            async Task RotatePreparationProxyAsync(long row,int attempt,string reason,CancellationToken preparingToken,bool removePrevious=false,bool deferPrevious=true)
            {
                for(var rotation=0;;rotation++)
                {
                    try{await RotateProxyAsync(row,attempt+rotation,reason,removePrevious:removePrevious,refreshHeaders:false,deferPrevious:deferPrevious,scopedToken:preparingToken);return;}
                    catch(Exception error)when(!preparingToken.IsCancellationRequested&&PreparationCanRetry(error))
                    {
                        removePrevious=false;deferPrevious=true;
                        if(trace is not null)await trace.Writer.WriteAsync(new(row,attempt+rotation,DateTimeOffset.UtcNow,"公共头/换入口重试","",RequestStageRunner.SafeReason(error),true,0){FailureKind=error.GetType().Name,TimeoutSeconds=options.ProxyTimeoutSeconds},CancellationToken.None);
                        await Task.Delay(Math.Min(5000,500*(rotation+1))+Random.Shared.Next(100,501),preparingToken);
                    }
                }
            }
            async Task<bool> TryRotateRetryEntryAsync(long row,int attempt,string address)
            {
                if(!options.UseProxyFlow)return true;
                // 网关模式：只有一条入口，换出口靠"换代次"（新连接 + 新会话 → 网关分配新 IP）。
                if(options.GatewayMode)
                {
                    if(verifierSession is Node.Engine.Verification.IRouteRotator rotator)rotator.RotateRoute();
                    // 入口本身不变（网关只有一条），不等待、不淘汰。
                    _=RotateProxyAsync(row,attempt,"AccountRetry",removePrevious:false,refreshHeaders:false,deferPrevious:false);
                    return true;
                }
                try{await RotateProxyAsync(row,attempt,"AccountRetry",removePrevious:false,refreshHeaders:false,deferPrevious:true);return true;}
                catch(Exception routeError)when(!token.IsCancellationRequested&&PreparationCanRetry(routeError))
                {
                    // Transport acquisition already exhausted its bounded budget.
                    // Keep the original retryable failure, not a missing-row placeholder.
                    workerProxy?.Dispose();workerProxy=null;workerProxyAddress="";
                    if(trace is not null)await trace.Writer.WriteAsync(new(row,attempt,DateTimeOffset.UtcNow,"重试/换入口失败",address,RequestStageRunner.SafeReason(routeError),false,0),CancellationToken.None);
                    return false;
                }
            }
            try
            {
                if(held is not null)
                {
                    var deviceStarted=Stopwatch.GetTimestamp();
                    try{await AlignDeviceRoute(0,1,dispatchToken);deviceCatalogId=await deviceCatalogue!.RegisterAsync(held.Device,held.Used,options.DeviceMaxUses,dispatchToken);}
                    finally{RecordStage("DeviceLease",deviceStarted);}
                }
                while(await input.Reader.WaitToReadAsync(token))
                {
                    if(job.StopRequested.IsCancellationRequested)return;
                    await WaitForResumeAsync(job,dispatchToken);
                    if(options.UseProxyFlow&&rotateWorkerProxy)
                        await RotateProxyAsync(0,1,"EntryUseLimit",removePrevious:false,refreshHeaders:false);
                    // A worker may only claim an account after its proxy, device and
                    // public headers are ready. Preparation failures therefore cannot
                    // create a result row with an empty device snapshot.
                    var preparingToken=preparationStop.Token; // Stop/EOF cancels unclaimed preparation in both modes.
                    for(var prepareAttempt=0;;prepareAttempt++)
                    {
                        var healthReported=false;
                        try
                        {
                            preparingToken.ThrowIfCancellationRequested();await WaitForResumeAsync(job,preparingToken);
                            await FreshPreparationProxy(preparingToken);
                            await AlignDeviceRoute(0,prepareAttempt+1,preparingToken);
                            if(job.Devices is not null)
                            {
                                if(held is null||!held.CanUse)
                                {
                                    var registration=await EnsureDeviceForRow(0,pendingRegistrationTimeout,preparingToken);pendingRegistrationTimeout=null;
                                    if(registration.Error is not null){healthReported=true;throw registration.Error;}
                                }
                                await held!.WaitUntilReadyAsync(preparingToken);
                            }
                            if(accountPreparation is not null)
                            {
                                using var preparationScope=requestStages.BeginScope(0,prepareAttempt+1,workerProxyAddress);
                                await accountPreparation.PrepareForAccountAsync(held?.Device,requestStages,preparingToken);
                            }
                            break;
                        }
                        catch(OperationCanceledException)when(!token.IsCancellationRequested&&preparationStop.IsCancellationRequested){return;}
                        catch(Exception error)when(!preparingToken.IsCancellationRequested&&PreparationCanRetry(error))
                        {
                            var address=workerProxy?.Value.Address??workerProxyAddress;
                            if(workerProxy is not null&&options.PublicHeadersThroughProxy)
                            {
                                // Direct device/header preparation is not evidence against the business proxy.
                                // Header readiness can fail outside EnsureDeviceForRow.
                                // Score it once in the shared pool before changing entry.
                                var retireRoute=!healthReported&&ReportPreparationRouteFailure(workerProxy,error);
                                await RotatePreparationProxyAsync(0,prepareAttempt+1,"DevicePreparationRetry",preparingToken,removePrevious:retireRoute);
                            }
                            lock(sync)job.View=job.View with{LatestIssue="设备/公共头准备重试中（当前 Worker 自动重试，任务继续）："+(error is RequestStageTimeoutException exactStage?SafeTerminalMessage(exactStage):RequestStageRunner.SafeReason(error))};
                            if(trace is not null)await trace.Writer.WriteAsync(new(0,prepareAttempt+1,DateTimeOffset.UtcNow,"设备准备/退避重试",address,RequestStageRunner.SafeReason(error),true,0){FailureKind=error.GetType().Name,TimeoutSeconds=options.ProxyTimeoutSeconds});
                            // Workers remain fully independent and uncapped, but failed
                            // preparation retries must not form one synchronized wave.
                            var retryDelay=(int)Math.Min(5000L,500L*(prepareAttempt+1L))+Random.Shared.Next(250,1251);
                            try{await Task.Delay(retryDelay,preparingToken);}
                            catch(OperationCanceledException)when(!token.IsCancellationRequested&&preparationStop.IsCancellationRequested){return;}
                        }
                    }
                    if(job.StopRequested.IsCancellationRequested)return;
                    await WaitForResumeAsync(job,dispatchToken);
                    MockLine received;
                    // Atomic admission boundary shared with Pause/Cancel. If this lock wins,
                    // the row is already claimed and must finish; otherwise no new row leaves
                    // the input channel after pause/stop becomes visible.
                    lock(sync)
                    {
                        if(job.View.Stopping||job.PauseSignal is not null)continue;
                        // Pause/resume may outlive header TTL. This query is RAM-only;
                        // a no-longer-ready worker goes back to preparation, not admission.
                        if(accountPreparation is not null&&!accountPreparation.IsReadyForAccount(held?.Device))continue;
                        // Preparation/pause may cross the soft expiry boundary. Do not
                        // admit another account on a stale, cooling or retiring entry.
                        if(options.UseProxyFlow&&(workerProxy is null||!workerProxy.CanStartAccount))continue;
                        if(!input.Reader.TryRead(out received))continue;
                        claimed=received;var claimedAt=Stopwatch.GetTimestamp();pendingRows[received.Row]=(claimedAt,claimedAt);Interlocked.Increment(ref dequeuedRows);
                    }
                    var item=received with{DeviceIndex=deviceCatalogId,DeviceUsed=held?.Used??0,DeviceLimit=held is null?0:options.DeviceMaxUses};
                    // Empty physical lines remain an ordered checkpoint so later source-line
                    // numbers stay exact, but they are not business results: do not validate,
                    // consume a device use, bind a proxy snapshot, or classify them as Other.
                    var result=item.Status switch
                    {
                        0=>item,
                        1=>item with{Status=Array.IndexOf(Categories,"Skipped"),Reason=3,ProxyIndex=-1,DeviceIndex=0,DeviceUsed=0,DeviceLimit=0},
                        _=>item with{Status=Array.IndexOf(Categories,"Other"),Reason=(byte)(item.Status==6?6:item.Status+2)}
                    };
                    var usedWorkerProxy=false;var completedAttempt=0;
                    DevicePool.Lease? rowDevice=null; // Bound only after this row starts using the lease.
                    if(item.Status==0)
                    {
                        if(accountSuccess is not null&&item.AccountKey is { } key&&accountSuccess.FindSuccess(key) is var known&&known>0){await PublishResultAsync(Skip(item),token);claimed=null;continue;}
                        if(accountSuccess is not null&&item.AccountKey is { } readyKey&&accountSuccess.FindSuccess(readyKey) is var readyLine&&readyLine>0){await PublishResultAsync(Skip(item),token);claimed=null;continue;}
                        item=item with{DeviceIndex=deviceCatalogId,DeviceUsed=held?.Used??0,DeviceLimit=held is null?0:options.DeviceMaxUses};
                        var active=Interlocked.Increment(ref inFlight);int old;do{old=Volatile.Read(ref peak);if(old>=active)break;}while(Interlocked.CompareExchange(ref peak,active,old)!=old);
                        try
                        {
                            for(var attempt=0;;attempt++)
                            {
                                TouchRow(item.Row);completedAttempt=attempt+1;
                                var lease=workerProxy;var attemptProxyAddress=lease?.Value.Address??"";var begin=Stopwatch.GetTimestamp();var stage="AccountVerification";
                                try
                                {
                                    var delay=options.DelayMs>0?options.DelayMs:Random.Shared.Next(options.MinDelayMs,options.MaxDelayMs+1);int prior;
                                    do{prior=Volatile.Read(ref scheduledMin);if(prior<=delay)break;}while(Interlocked.CompareExchange(ref scheduledMin,delay,prior)!=prior);
                                    do{prior=Volatile.Read(ref scheduledMax);if(prior>=delay)break;}while(Interlocked.CompareExchange(ref scheduledMax,delay,prior)!=prior);
                                    stage="AccountVerification";begin=Stopwatch.GetTimestamp();
                                    token.ThrowIfCancellationRequested();
                                    if(accountSuccess is not null&&item.AccountKey is { } finalKey&&accountSuccess.FindSuccess(finalKey) is var finalLine&&finalLine>0){result=Skip(item);break;}
                                    // Finish all retries of this account on its original lease, even
                                    // at the use limit. Never carry that exception into the next row.
                                    if(held is not null&&!held.CanUse&&!ReferenceEquals(held,rowDevice))await ReleaseDevice();
                                    if(held is not null&&ReferenceEquals(held,rowDevice))await held.WaitUntilReadyAsync(token,retry:true);
                                    // Pauses/cooldowns may outlive a route. In-flight work may finish,
                                    // but an expired lease must never start another account request.
                                    if(options.UseProxyFlow&&(workerProxy is null||!workerProxy.Valid))
                                    {
                                        stage="DevicePreparation";
                                        await RotateProxyAsync(item.Row,attempt+1,"LeaseExpired",removePrevious:false);
                                    }
                                    lease=workerProxy;attemptProxyAddress=lease?.Value.Address??"";
                                    // Replacement preparation belongs to this account attempt.
                                    // A transient Anisette/header failure is therefore handled by
                                    // the same bounded retry loop instead of aborting the whole task.
                                    if(held is null){stage="DevicePreparation";await RegisterReplacementDevice(item.Row,attempt+1);}
                                    if(options.UseProxyFlow)item=item with{ProxyIndex=lease!.Value.CatalogId};
                                    if(trace is not null&&options.UseProxyFlow)await trace.Writer.WriteAsync(new(item.Row,attempt+1,DateTimeOffset.UtcNow,stage,attemptProxyAddress,"Connected",false,Stopwatch.GetElapsedTime(begin).TotalMilliseconds),CancellationToken.None);
                                    if(held is not null)
                                    {
                                        var retryDevice=ReferenceEquals(held,rowDevice);
                                        item=item with{DeviceIndex=deviceCatalogId,DeviceUsed=await held.BeginUseAsync(token,retry:retryDevice),DeviceLimit=options.DeviceMaxUses};
                                        rowDevice=held;if(!retryDevice)Interlocked.Increment(ref job.DeviceUses);
                                    }
                                    stage="AccountVerification";AccountVerificationResult verification;
                                    var request=new AccountVerificationRequest(new(job.SourcePath,item.Row,item.Offset,item.Length),held?.Device,lease?.Value.Address??"",delay,options.Seed,options.SuccessPercent,requestStages)
                                    {
                                        PreparationStop=job.StopRequested.Token,PreparedAdmission=accountPreparation is not null,
                                        RouteIsValid=options.UseProxyFlow?()=>lease?.Valid==true:null
                                    };
                                    using var requestTrace=requestStages.BeginScope(item.Row,attempt+1,attemptProxyAddress);
                                    var verificationStarted=Stopwatch.GetTimestamp();
                                    try{usedWorkerProxy=options.UseProxyFlow;verification=await (verifierSession?.VerifyAsync(request,token)??verifier.VerifyAsync(request,token));item=item with{SrpComputeMicroseconds=checked(item.SrpComputeMicroseconds+verification.SrpComputeMicroseconds)};}
                                    finally{var verificationMs=Stopwatch.GetElapsedTime(verificationStarted).TotalMilliseconds;RecordStage("PrimaryVerification",verificationStarted);item=item with{VerificationElapsedMs=item.VerificationElapsedMs+verificationMs};held?.CompleteUse();}
                                    // A successful preparation/greeting is not proof that the later
                                    // business CONNECT tunnel works. Feed tunnel failures back to the
                                    // same shared entry score, even when account retries are disabled.
                                    // A real HTTP response (including 503) proves tunnel connectivity;
                                    // it must not be treated as evidence of a broken entry.
                                    if(lease is not null)
                                    {
                                        if(verification.Evidence?.BusinessCode is "NET_PROXY" or "NET_PROXY_AUTH")
                                        {
                                            job.LivePool!.Evict(lease);Interlocked.Increment(ref proxyEntryFailures);
                                        }
                                        else if(verification.Evidence?.HttpStatus is >=100)job.LivePool!.ReportPreparationSuccess(lease);
                                    }
                                    if(verification.Evidence?.BusinessCode=="PROXY_LEASE_EXPIRED")
                                    {
                                        using var routeStop=CancellationTokenSource.CreateLinkedTokenSource(token,job.StopRequested.Token);
                                        try{await RotatePreparationProxyAsync(item.Row,attempt+1,"HardExpiryBeforeSend",routeStop.Token,removePrevious:false,deferPrevious:false);}
                                        catch(OperationCanceledException)when(job.StopRequested.IsCancellationRequested&&!token.IsCancellationRequested){throw new AccountPreparationStoppedException();}
                                        attempt--;continue; // Expiry/preparation is not an account request attempt.
                                    }
                                    var retryable=IsRetryableAccountResult(verification);
                                    if(retryable)
                                    {
                                        var measuredTimeout=verification.Evidence?.IsTimeout==true||verification.Evidence?.BusinessCode is "NET_TIMEOUT" or "STAGE_TIMEOUT"||verification.Outcome==AccountOutcome.Timeout&&verification.Evidence is null;
                                        var retry=attempt<options.ProxyRetryCount;
                                        // EC:-1 means Apple refused to process the request for this exit:
                                        // retire the entry at once instead of only cooling it. Eviction is
                                        // idempotent and never revokes a peer's healthy lease, so a second
                                        // worker hitting the same dead entry just re-reports nothing.
                                        // Exit-level faults retire the entry at once. The pre-lease probe only
                                        // proves the SOCKS5 greeting answers; a proxy that then refuses the
                                        // CONNECT to the target (or resets it) surfaces here as NET_PROXY /
                                        // NET_NETWORK, and keeping it only repeats the failure.
                                        var code=verification.Evidence?.BusinessCode;
                                        // 网关模式：出口只有一条，换 IP = 换代次（新连接 + 新会话），绝不淘汰该条目。
                                        if(options.GatewayMode)
                                        {
                                            if(verifierSession is Node.Engine.Verification.IRouteRotator gatewayRotator)gatewayRotator.RotateRoute();
                                            if(code is AppleVerdict.CannotProcessRetryCode or "NET_PROXY" or "NET_PROXY_AUTH" or "NET_NETWORK")
                                                Interlocked.Increment(ref proxyEntryFailures);
                                        }
                                        else if(lease is not null&&code is AppleVerdict.CannotProcessRetryCode or "NET_PROXY" or "NET_PROXY_AUTH" or "NET_NETWORK")
                                        {
                                            job.LivePool!.Evict(lease);Interlocked.Increment(ref proxyEntryFailures);
                                        }
                                        else if(lease is not null&&code is not("NET_PROXY" or "NET_PROXY_AUTH")&&verification.Evidence?.HttpStatus!=503)
                                            job.LivePool!.ReportQualityFailure(lease);
                                        // Even with zero extra attempts, the NEXT account must not reuse
                                        // this failed route.503 also rotates, but is not penalized as a bad IP.
                                        rotateWorkerProxy=true;
                                        if(measuredTimeout||retry)item=item with{TimeoutCount=item.TimeoutCount+1};
                                        Interlocked.Increment(ref businessTimeouts);
                                        if(trace is not null)await trace.Writer.WriteAsync(new(item.Row,attempt+1,DateTimeOffset.UtcNow,"AccountVerification",attemptProxyAddress,verification.Evidence?.BusinessCode??"RetryableError",retry,Stopwatch.GetElapsedTime(begin).TotalMilliseconds),CancellationToken.None);
                                        // All recognized retryable errors share one policy. Error
                                        // hints never retire this account's sticky device or invalidate
                                        // a still-usable header generation.
                                        verification=verification with{Outcome=AccountOutcome.Timeout,RetireDevice=false,Recovery=RecoveryAction.ReplaceIp};
                                        if(retry&&await TryRotateRetryEntryAsync(item.Row,attempt+1,attemptProxyAddress))continue;
                                    }
                                    if(!retryable&&lease is not null)job.LivePool!.ReportBusinessSuccess(lease);
                                    Interlocked.Add(ref waitTicks,Stopwatch.GetTimestamp()-begin);Interlocked.Increment(ref waits);
                                    var outcome=Array.IndexOf(Categories,verification.Outcome.ToString());if(outcome<4)throw new InvalidOperationException("Verifier returned invalid outcome.");result=item with{Status=outcome,Reason=(byte)(outcome==11?8:0),Evidence=SoftwareDiagnostics.Final(verification),DeferredRetry=verification.Outcome==AccountOutcome.Timeout&&options.DeferredTimeoutLimit>0,LastProxyAddress=attemptProxyAddress};
                                    break;
                                }
                                catch(AccountPreparationStoppedException){throw;}
                                catch(Exception error)when(!token.IsCancellationRequested&&PreparationCanRetry(error))
                                {
                                    var preparationFailure=stage=="DevicePreparation"||IsDeviceOrPublicHeaderFailure(error);
                                    var timedOut=SoftwareDiagnostics.IsTimeout(error);
                                    var retryable=preparationFailure||IsRetryableAccountException(error);
                                    var retry=retryable&&attempt<options.ProxyRetryCount;
                                    if(retryable)
                                    {
                                        rotateWorkerProxy=true;
                                        if(lease is not null)
                                        {if(IsExplicitProxyFailure(error)){job.LivePool!.Evict(lease);Interlocked.Increment(ref proxyEntryFailures);}else if(!IsServiceUnavailable(error))job.LivePool!.ReportQualityFailure(lease);}
                                    }
                                    if(timedOut||retry)item=item with{TimeoutCount=item.TimeoutCount+1};
                                    if(retryable)Interlocked.Increment(ref businessTimeouts);
                                    if(preparationFailure)
                                    {
                                        var failed=Interlocked.Increment(ref devicePreparationFailures);
                                        lock(sync)if(job.View.State=="Running")job.View=job.View with{DevicePreparationFailures=failed,LatestIssueRow=item.Row,LatestIssue="第"+item.Row+"行准备阶段未完成，按本行重试上限处理："+RequestStageRunner.SafeReason(error)};
                                    }
                                    if(trace is not null)await trace.Writer.WriteAsync(new(item.Row,attempt+1,DateTimeOffset.UtcNow,stage,attemptProxyAddress,RequestStageRunner.SafeReason(error),retry,Stopwatch.GetElapsedTime(begin).TotalMilliseconds),CancellationToken.None);
                                    if(retry&&await TryRotateRetryEntryAsync(item.Row,attempt+1,attemptProxyAddress))continue;
                                    // Timeout here is the final retryable-error category, not a
                                    // claim that every failure was an elapsed network timeout.
                                    result=item with{Evidence=SoftwareDiagnostics.FromException(error),Status=retryable?Array.IndexOf(Categories,"Timeout"):Array.IndexOf(Categories,"Other"),Reason=(byte)(timedOut?16:12),DeferredRetry=retryable&&options.DeferredTimeoutLimit>0,LastProxyAddress=attemptProxyAddress};break;
                                }
                                finally{}
                            }
                        }
                        finally{Interlocked.Decrement(ref inFlight);}
                    }
                    // The consumer owns a determined result before any potentially slow cleanup.
                    // Clear claimed AFTER handoff, so cleanup failure cannot republish this row.
                    await PublishResultAsync(result,token);claimed=null;
                    try
                    {
                        // Auxiliary indexing/terminal tracing must not delay the row's handoff
                        // either. This Worker still waits before its next account/device return.
                        if(result.Status==Array.IndexOf(Categories,"PasswordCorrect")&&accountSuccess is not null&&item.AccountKey is { } successfulKey)
                            await accountSuccess.MarkSucceededAsync(successfulKey,item.Row,token);
                        if(trace is not null&&item.Status==0&&result.Status!=Array.IndexOf(Categories,"Skipped"))
                            await trace.Writer.WriteAsync(new(item.Row,completedAttempt,DateTimeOffset.UtcNow,"MockResult",result.LastProxyAddress,Categories[result.Status],false,result.VerificationElapsedMs){DeviceId=held?.Device.Id??"",DeviceModel=held?.Device.Model??"",DeviceOsVersion=held?.Device.OsVersion??""},CancellationToken.None);
                        if(held is not null&&!held.CanUse)await ReleaseDevice();
                    }
                    catch(Exception followupError){AbortTask(followupError,"ResultFollowup");throw;}
                    if(usedWorkerProxy&&workerProxy is not null&&options.ProxyMaxUses>0&&++workerProxyUses>=options.ProxyMaxUses)rotateWorkerProxy=true;
                }
            }
            catch(AccountPreparationStoppedException)when(claimed is { } unfinished&&job.StopRequested.IsCancellationRequested&&!token.IsCancellationRequested)
            {
                // An administrative checkpoint, not an account verdict or a timeout.
                await PublishResultAsync(unfinished with{Status=Array.IndexOf(Categories,"Skipped"),Reason=19,
                    Evidence=new(null,"USER_STOPPED_UNVERIFIED","未执行","用户停止／未完成：未取得账号业务结论，可重跑此行。")},CancellationToken.None);
                claimed=null;
            }
            catch(Exception error)when(claimed is { } lost&&!token.IsCancellationRequested)
            {
                if(error is RequestStageTimeoutException stageTimeout)Interlocked.CompareExchange(ref registrationTimeout,stageTimeout,null);
                // A claimed row must always return exactly one result. Publish an explicit
                // "no business conclusion" row before the supervisor restarts this slot; a silently
                // dropped row would block the ordered commit prefix for every later row.
                var fallback=lost with{Status=11,Reason=17,Evidence=new VerificationEvidence(null,"ROW_NOT_RETURNED","未执行","第"+lost.Row+"行处理中断（"+RequestStageRunner.SafeReason(error)+"），未获得业务结论；可重跑该行。")};
                try{await PublishResultAsync(fallback,CancellationToken.None);}catch{}
                throw;
            }
            catch(RequestStageTimeoutException timeout)when(!token.IsCancellationRequested)
            {
                // Bubble to the worker supervisor. It restarts this slot after jitter;
                // a transient provider/route failure must never terminate the task.
                Interlocked.CompareExchange(ref registrationTimeout,timeout,null);
                throw;
            }
            catch(Exception error)when(!token.IsCancellationRequested&&PreparationCanRetry(error)){throw;}
            catch(Exception error){AbortTask(error,"Worker");throw;}
            finally{workerProxy?.Dispose();await ReleaseDevice();if(verifierSession is not null)await verifierSession.DisposeAsync();}
        }
        async Task PreparedWorkerAttempt(int slot)
        {
            if(options.KeepPreparingDevices){await Worker(slot,null,null);return;}
            ExpiringProxyPool.Lease? route=null;DevicePool.Lease? prepared=null;RequestStageTimeoutException? preparedTimeout=null;
            try
            {
                route=await AcquireVerifiedProxyAsync(0,1,"InitialBind",preparationStop.Token);
                try{prepared=await PrepareDevice(slot,route?.Value.Address??"",preparationStop.Token);}
                catch(RequestStageTimeoutException error)when(!dispatchToken.IsCancellationRequested)
                {
                    preparedTimeout=error;ReportDevicePreparationFailure(error);
                }
                var handoff=prepared;prepared=null;
                var handoffRoute=route;route=null;await Worker(slot,handoff,handoffRoute,preparedTimeout);
            }
            catch(OperationCanceledException)when(preparationStop.IsCancellationRequested&&!token.IsCancellationRequested){return;}
            catch(IOException error)when(!dispatchToken.IsCancellationRequested)
            {
                Interlocked.CompareExchange(ref proxyPreparationFailure,error,null);
                lock(sync)job.View=job.View with{LatestIssue="代理入口准备重试中（当前 Worker 自动重试，任务继续）："+RequestStageRunner.SafeReason(error)};
                throw;
            }
            catch(Exception error)when(!dispatchToken.IsCancellationRequested&&PreparationCanRetry(error)){if(route is not null)ReportPreparationRouteFailure(route,error);throw;}
            catch(Exception error){AbortTask(error,"WorkerPreparation");throw;}
            finally{if(prepared is not null)await prepared.DisposeAsync();route?.Dispose();}
        }
        async Task PreparedWorker(int slot)
        {
            for(var restart=0;;restart++)
            {
                if(job.StopRequested.IsCancellationRequested&&!token.IsCancellationRequested)return;
                try{await PreparedWorkerAttempt(slot);return;}
                catch(OperationCanceledException)when(job.StopRequested.IsCancellationRequested&&!token.IsCancellationRequested){return;}
                catch(OperationCanceledException)when(token.IsCancellationRequested){throw;}
                catch(Exception error)when(!token.IsCancellationRequested&&PreparationCanRetry(error))
                {
                    var reason=error is RequestStageTimeoutException?SafeTerminalMessage(error):RequestStageRunner.SafeReason(error);
                    lock(sync)if(job.View.State=="Running")job.View=job.View with{LatestIssue="Worker 自动重试中（任务继续）："+reason};
                    var delay=(int)Math.Min(5000L,500L*(restart+1L))+Random.Shared.Next(250,1251);
                    await Task.Delay(delay,token);
                }
                catch(Exception error){AbortTask(error,"WorkerSupervisorOrCleanup");throw;}
            }
        }
        async Task WriteResults()
        {
            using var resultSource=new FileStream(job.SourcePath,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
            var credentialBytes=new byte[MaximumLineBytes];var credentialUtf8=new UTF8Encoding(false,true);
            var waiting = new Dictionary<long, MockLine>();long highestReturnedRow=0; var record = new byte[32]; var index = new byte[8];var deviceBytes=new byte[12];var nextPhysicalRow=firstRow;
            long lastOffset=0,lastSpan=0;
            // One committed row: ordered binary index plus the optional SQLite/evidence sidecars.
            void WriteRow(MockLine item)
            {
                using var observedWrite=orderedObservation.Measure(3);
                BinaryPrimitives.WriteInt64LittleEndian(record, item.Offset); BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(8), item.Length); BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(16), item.Span); record[24] = (byte)item.Status; record[25] = item.Reason;
                if(sqlResults is not null)
                {
                    AccountCredentials? credentials=null;
                    try
                    {
                        if(item.Length is <=0 or >MaximumLineBytes)throw new FormatException("Account line size invalid.");
                        resultSource.Position=item.Offset;var length=(int)item.Length;resultSource.ReadExactly(credentialBytes.AsSpan(0,length));
                        var bom=item.Row==1&&credentialBytes.AsSpan(0,length).StartsWith(new byte[]{239,187,191})?3:0;
                        if(!AccountPasswordFormat.TrySplit(credentialBytes.AsSpan(bom,length-bom),out var separator,out var delimiter))throw new FormatException("Account delimiter invalid.");
                        credentials=new(credentialUtf8.GetString(credentialBytes,bom,separator),credentialUtf8.GetString(credentialBytes,bom+separator+delimiter,length-bom-separator-delimiter));
                    }
                    catch(Exception e)when(e is FormatException or System.Text.DecoderFallbackException){ }
                    using(orderedObservation.Measure(4))sqlResults.Append(item.Row,credentials,Categories[item.Status],item.Offset,item.Length,item.Evidence,item.TimeoutCount,(int)Math.Clamp(Math.Round(item.VerificationElapsedMs),0,int.MaxValue),item.SrpComputeMicroseconds,item.DeviceUsed,item.DeviceLimit,item.Reason,item.ProxyIndex,item.DeviceIndex);
                    if(item.DeferredRetry)
                    {
                        sqlResults.EnqueueDeferred(item.Row,item.Evidence?.BusinessCode??"Timeout");
                        deferredTimeouts.Enqueue(item);Interlocked.Increment(ref deferredQueued);
                    }
                }
                using(orderedObservation.Measure(5))evidenceStore?.Append(item.Evidence);
                if(durationIndex is not null){BinaryPrimitives.WriteInt32LittleEndian(index,(int)Math.Clamp(Math.Round(item.VerificationElapsedMs),0,int.MaxValue));durationIndex.Write(index.AsSpan(0,4));}
                if(srpComputeIndex is not null){BinaryPrimitives.WriteInt32LittleEndian(index,item.SrpComputeMicroseconds);srpComputeIndex.Write(index.AsSpan(0,4));}
                record[26]=options.UseProxyFlow?(byte)2:(byte)0;record[27]=(byte)Math.Clamp(item.TimeoutCount,0,byte.MaxValue);BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(28),item.ProxyIndex);
                if(deviceIndex is not null){BinaryPrimitives.WriteInt32LittleEndian(deviceBytes,item.DeviceIndex);BinaryPrimitives.WriteInt32LittleEndian(deviceBytes.AsSpan(4),item.DeviceUsed);BinaryPrimitives.WriteInt32LittleEndian(deviceBytes.AsSpan(8),item.DeviceLimit);deviceIndex.Write(deviceBytes);}
                records!.Write(record); BinaryPrimitives.WriteInt64LittleEndian(index, rows); categoryStreams[item.Status].Write(index);
                rows++;nextPhysicalRow++;counts[item.Status]++; committed = item.Offset + item.Span; window.Release();
                // Only the ordered consumer can accept a row. A late Worker event
                // discarded after a placeholder must not count the same row twice.
                if(item.Status==Array.IndexOf(Categories,"Skipped")&&item.Evidence?.BusinessCode=="USER_STOPPED_UNVERIFIED")preparationStoppedRows++;
                else if(item.Status==Array.IndexOf(Categories,"Other")&&item.Evidence?.BusinessCode=="ROW_NOT_RETURNED")unreturnedRows++;
                lastOffset=item.Offset;lastSpan=item.Span;pendingRows.TryRemove(item.Row,out _);Interlocked.Exchange(ref commitHead,nextPhysicalRow);
                Interlocked.Exchange(ref orderedObservation.HeadRow,nextPhysicalRow);Interlocked.Exchange(ref orderedObservation.ActualRowsWritten,rows);Volatile.Write(ref orderedObservation.Waiting,waiting.Count);Volatile.Write(ref orderedObservation.HeadReturned,waiting.ContainsKey(nextPhysicalRow)?1:0);
            }
            bool Drain()
            {
                using var observedDrain=orderedObservation.Measure(2);
                var began=Stopwatch.GetTimestamp();var written=0;
                while(written<256&&Stopwatch.GetElapsedTime(began).TotalMilliseconds<25&&waiting.Remove(nextPhysicalRow,out var item)){WriteRow(item);written++;}
                return written>0;
            }
            // Exact byte range of one source row, resolved on demand instead of keeping per-row
            // offsets in memory. Only used for rows that never returned their own result.
            bool TryLocate(long row,out long offset,out long length,out long span)
            {
                offset=0;length=0;span=0;if(row<firstRow)return false;
                // lastOffset+lastSpan is the first byte of nextPhysicalRow, so the scan starts there and
                // counts physical rows from it. Before the first commit the scan starts at the file head.
                long current=1,start=0;
                if(nextPhysicalRow>firstRow)
                {
                    current=nextPhysicalRow;start=lastOffset+lastSpan;
                    if(row<current)return false;
                }
                try
                {
                    using var scan=new FileStream(job.SourcePath,FileMode.Open,FileAccess.Read,FileShare.Read,32768,FileOptions.SequentialScan);
                    scan.Position=start;var buffer=new byte[32768];var at=0;var count=0;var position=start;
                    int NextByte(){if(at==count){count=scan.Read(buffer,0,buffer.Length);at=0;if(count<=0)return -1;}return buffer[at++];}
                    var target=current==row?start:-1L;
                    while(true)
                    {
                        var value=NextByte();
                        if(value<0)
                        {
                            if(target<0)return false;
                            offset=target;length=position-target;span=length;return true;
                        }
                        position++;
                        if(value is not (13 or 10))continue;
                        var delimiter=1;
                        if(value==13){var peek=NextByte();if(peek==10){delimiter=2;position++;}else if(peek>=0)at--;}
                        if(target>=0){offset=target;length=position-delimiter-target;span=position-target;return length>=0;}
                        current++;target=current==row?position:-1;
                    }
                }
                catch(IOException){return false;}
            }
            // Publish one explicit "no business conclusion" row so the ordered prefix can advance.
            bool PublishUnreturned(long row,byte reason,string detail)
            {
                if(!TryLocate(row,out var offset,out var length,out var span))return false;
                var placeholder=new MockLine(row,offset,length,span,Array.IndexOf(Categories,"Other"),reason,Evidence:new VerificationEvidence(null,"ROW_NOT_RETURNED","未执行",detail));
                WriteRow(placeholder);
                Interlocked.Increment(ref recoveredRows);
                // The operator must see the placeholder move through the same counters as a real result.
                PublishLive(placeholder);
                return true;
            }
            bool RecoverHead(bool terminal)
            {
                var head=nextPhysicalRow;
                if(head>=firstRow+Interlocked.Read(ref dequeuedRows))return false;   // not claimed yet: nothing to recover
                if(waiting.ContainsKey(head))return false;                            // already returned, commits next
                var claimed=pendingRows.TryGetValue(head,out var progress);
                if(!terminal&&claimed)
                {
                    if(progress.ProgressAt<0)return false; // produced, still queued for the consumer
                    if(requestStages.HasActiveRequestWithinBudget(head))return false; // Owned, active request is not a lost row.
                    if(progress.ProgressAt>0&&Stopwatch.GetTimestamp()-progress.ProgressAt<rowDeadlineTicks)return false;
                    // A simultaneous completed stage/queued result wins over expiry.
                    if(!pendingRows.TryUpdate(head,(progress.ClaimedAt,0),progress))return false;
                }
                var detail=claimed
                    ?"第"+head+"行超过"+rowDeadlineSeconds+"秒未观察到请求完成或重试进展，未获得业务结论；已按占位提交，可重跑该行。"
                    :"第"+head+"行结果未回传（处理该行的工作线程已退出），未获得业务结论；已按占位提交，可重跑该行。";
                if(!PublishUnreturned(head,(byte)(claimed?18:17),detail))return false;
                Drain();
                lock(sync)if(job.View.State=="Running")job.View=job.View with{LatestIssueRow=head,LatestIssue="第"+head+"行结果未回传，已按“未获得业务结论”占位提交；后续结果继续入库，可重跑该行。"};
                return true;
            }
            // Bounded live view for operators, in the same accounting the durable prefix uses.
            void PublishLive(MockLine result)
            {
                var returned=Interlocked.Increment(ref finishedRows);
                Interlocked.Increment(ref liveCounts[result.Status]);
                var issue=result.Status is 10 or 11
                    ?Categories[result.Status]+"："+DisplayReason(result.Evidence,result.Reason,result.Evidence?.SoftwareError?.Category=="Fatal"?"原始响应见 errors.txt":"")
                    :"";
                using(workspaceLock.Observe(sync,"PublishLive"))if(job.View.State=="Running")
                {
                    job.LiveResults.Enqueue(result);while(job.LiveResults.Count>LiveResultCapacity)job.LiveResults.Dequeue();
                    if(!job.LiveByCategory.TryGetValue(result.Status,out var categoryCache))job.LiveByCategory[result.Status]=categoryCache=new();
                    categoryCache.Enqueue(result);while(categoryCache.Count>LiveResultCapacity)categoryCache.Dequeue();
                    job.View=job.View with
                    {
                        RowsFinished=returned,
                        ResultsAwaitingCommit=Math.Max(0,returned-rows),
                        Counts=Categories.Select((c,i)=>(c,i)).ToDictionary(p=>p.c,p=>Volatile.Read(ref liveCounts[p.i])),
                        LatestIssueRow=issue.Length==0?job.View.LatestIssueRow:result.Row,
                        LatestIssue=issue.Length==0?job.View.LatestIssue:issue
                    };
                }
            }
            async Task ProcessAsync(MockLine result,bool terminal)
            {
                using var observedResult=orderedObservation.Measure(1);
                if(result.Row<nextPhysicalRow)return;                       // recovered row: its late result is redundant
                if(!waiting.TryAdd(result.Row,result))return;
                highestReturnedRow=Math.Max(highestReturnedRow,result.Row);                // exactly one result per physical row
                reorderPeak=Math.Max(reorderPeak,waiting.Count);
                Volatile.Write(ref orderedObservation.Waiting,waiting.Count);Volatile.Write(ref orderedObservation.HeadReturned,waiting.ContainsKey(nextPhysicalRow)?1:0);
                PublishLive(result);
                Drain();
                lock(sync)if(job.View.State=="Running")job.View=job.View with{ResultsAwaitingCommit=Math.Max(0,Interlocked.Read(ref finishedRows)-rows)};
            }
            // Terminal backfill: everything already returned is persisted, and rows the task claimed
            // but never answered get one explicit placeholder instead of blocking the whole tail.
            async ValueTask FlushWaiting()
            {
                if(waiting.Count==0)return;
                var highest=highestReturnedRow;var flushed=0;
                while(nextPhysicalRow<=highest)
                {
                    if((flushed++&255)==0)await Task.Yield();
                    if(waiting.Remove(nextPhysicalRow,out var given)){WriteRow(given);if(clock.ElapsedMilliseconds-lastCommit>=500)Commit("Running");continue;}
                    if(!PublishUnreturned(nextPhysicalRow,17,"第"+nextPhysicalRow+"行在任务结束前未返回结果，未获得业务结论；已按占位提交，可重跑该行。"))break;
                }
                Interlocked.Exchange(ref commitHead,nextPhysicalRow);
            }
            try
            {
                var nextWatchdogMs=1000L;
                while(true)
                {
                    // Bound BOTH channel consumption and contiguous ordered writes.
                    // A busy channel or a large newly-unblocked prefix must yield to
                    // watchdog/progress publication, not require a quiet gap.
                    var processed=Drain();var slice=Stopwatch.GetTimestamp();var consumed=0;
                    while(consumed<256&&Stopwatch.GetElapsedTime(slice).TotalMilliseconds<25&&output.Reader.TryRead(out var ready))
                    {processed=true;consumed++;await ProcessAsync(ready,false);}
                    var dueMs=nextWatchdogMs-clock.ElapsedMilliseconds;
                    if(dueMs<=0)
                    {
                        // Bounded watchdog. Results may keep arriving behind one stuck row, so the check
                        // runs on the clock instead of waiting for a quiet gap that may never come.
                        nextWatchdogMs=clock.ElapsedMilliseconds+1000;
                        // Pause only closes account admission. Already claimed rows and their
                        // ordered commits remain active, so the watchdog and checkpoint writer do too.
                        for(var i=0;i<256&&RecoverHead(false);i++){ }
                        if(clock.ElapsedMilliseconds-lastCommit>=500)Commit("Running");
                        continue;
                    }
                    if(processed){if(clock.ElapsedMilliseconds-lastCommit>=500)Commit("Running");continue;}
                    var reading=output.Reader.WaitToReadAsync(token).AsTask();
                    if(await Task.WhenAny(reading,Task.Delay((int)Math.Min(dueMs,1000),token))!=reading)continue;
                    if(!await reading)break;
                }
                await FlushWaiting();
            }
            catch(OperationCanceledException)
            {
                // Stop is a terminal request, not a reason to drop results that already returned.
                try
                {
                    while(output.Reader.TryRead(out var result))await ProcessAsync(result,true);
                    await FlushWaiting();
                }
                catch(Exception drainError){AbortTask(drainError,"ResultWriterDrain");throw;}
                throw;
            }
            catch(Exception error){AbortTask(error,"ResultWriter");throw;}
        }
        async Task ApplyDeferredUpdate(MockLine previous,MockLine updated)
        {
            var ordinal=checked(updated.Row-firstRow);if(ordinal<0||ordinal>=rows)throw new InvalidDataException("Deferred result ordinal invalid.");
            AccountCredentials? credentials=null;
            try{credentials=await new AccountRecord(job.SourcePath,updated.Row,updated.Offset,updated.Length).ReadCredentialsAsync(CancellationToken.None);}
            catch(Exception error)when(error is FormatException or DecoderFallbackException){}
            sqlResults!.UpdateDeferred(updated.Row,credentials,Categories[updated.Status],updated.Evidence,updated.TimeoutCount,(int)Math.Clamp(Math.Round(updated.VerificationElapsedMs),0,int.MaxValue),updated.SrpComputeMicroseconds,updated.DeviceUsed,updated.DeviceLimit,updated.Reason,updated.ProxyIndex,updated.DeviceIndex);
            var record=new byte[32];BinaryPrimitives.WriteInt64LittleEndian(record,updated.Offset);BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(8),updated.Length);BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(16),updated.Span);record[24]=(byte)updated.Status;record[25]=updated.Reason;record[26]=options.UseProxyFlow?(byte)2:(byte)0;record[27]=(byte)Math.Clamp(updated.TimeoutCount,0,byte.MaxValue);BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(28),updated.ProxyIndex);
            records!.Position=checked(ordinal*32);records.Write(record);records.Position=records.Length;
            var fixed4=new byte[4];if(durationIndex is not null){BinaryPrimitives.WriteInt32LittleEndian(fixed4,(int)Math.Clamp(Math.Round(updated.VerificationElapsedMs),0,int.MaxValue));durationIndex.Position=checked(ordinal*4);durationIndex.Write(fixed4);durationIndex.Position=durationIndex.Length;}
            if(srpComputeIndex is not null){BinaryPrimitives.WriteInt32LittleEndian(fixed4,updated.SrpComputeMicroseconds);srpComputeIndex.Position=checked(ordinal*4);srpComputeIndex.Write(fixed4);srpComputeIndex.Position=srpComputeIndex.Length;}
            if(deviceIndex is not null){var fixed12=new byte[12];BinaryPrimitives.WriteInt32LittleEndian(fixed12,updated.DeviceIndex);BinaryPrimitives.WriteInt32LittleEndian(fixed12.AsSpan(4),updated.DeviceUsed);BinaryPrimitives.WriteInt32LittleEndian(fixed12.AsSpan(8),updated.DeviceLimit);deviceIndex.Position=checked(ordinal*12);deviceIndex.Write(fixed12);deviceIndex.Position=deviceIndex.Length;}
            evidenceStore?.Replace(ordinal,updated.Evidence);
            if(previous.Status!=updated.Status){counts[previous.Status]--;counts[updated.Status]++;Interlocked.Decrement(ref liveCounts[previous.Status]);Interlocked.Increment(ref liveCounts[updated.Status]);}
            Interlocked.Increment(ref deferredCompleted);if(updated.Status!=Array.IndexOf(Categories,"Timeout"))Interlocked.Increment(ref deferredResolved);
            PublishPool();
        }
        void RebuildCategoryIndexes()
        {
            if(Interlocked.Read(ref deferredCompleted)==0)return;
            foreach(var stream in categoryStreams){stream.SetLength(0);stream.Position=0;}
            records!.Flush();var record=new byte[32];var index=new byte[8];
            for(long ordinal=0;ordinal<rows;ordinal++)
            {
                records.Position=checked(ordinal*32);records.ReadExactly(record);var status=record[24];if(status>=categoryStreams.Count)throw new InvalidDataException("Deferred result status invalid.");
                BinaryPrimitives.WriteInt64LittleEndian(index,ordinal);categoryStreams[status].Write(index);
            }
            records.Position=records.Length;
        }
        async Task RetryDeferredAsync(MockLine original,int slot,IAccountVerifierSession? session,Func<MockLine,ValueTask> deliver)
        {
            var item=original with{DeferredRetry=false};var usedAddresses=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var deferredAttempt=0;
            using var prepareStop=CancellationTokenSource.CreateLinkedTokenSource(token,job.StopRequested.Token);
            var preparationToken=prepareStop.Token;
            var accountPreparation=session as IAccountVerifierPreparation??verifier as IAccountVerifierPreparation;
            var deliveryStarted=false;var hasBusinessResult=false;
            async ValueTask Deliver()
            {deliveryStarted=true;await deliver(item);}
            while(item.TimeoutCount<options.DeferredTimeoutLimit&&!job.StopRequested.IsCancellationRequested)
            {
                ExpiringProxyPool.Lease? route=null;DevicePool.Lease? freshDevice=null;var deviceCatalogId=0;var began=false;deferredAttempt++;var freshPreparationScope=new object();
                try
                {
                    // Preparing a one-use group never spends the account retry budget.
                    // EOF has already ended primary admission; only stop/host cancel ends this preparation.
                    while(true)
                    {
                        preparationToken.ThrowIfCancellationRequested();await WaitForResumeAsync(job,preparationToken);
                        try
                        {
                            if(options.UseProxyFlow&&job.Refill is null&&usedAddresses.Count>=job.LivePool!.Snapshot().Available)usedAddresses.Clear();
                            route=await AcquireVerifiedProxyAsync(item.Row,options.ProxyRetryCount+1+deferredAttempt,"DeferredFreshRetry",preparationToken,excludeAddresses:usedAddresses);
                            using var preparationScope=requestStages.BeginScope(item.Row,options.ProxyRetryCount+1+deferredAttempt,route?.Value.Address??"");
                            if(job.Devices is not null)
                                freshDevice=await job.Devices.RentAsync(new(job.Owner,job.View.Id,slot,requestStages,route?.Value.Address??"",options.PublicHeadersThroughProxy,1,
                                    ForceNewIdentity:true,FreshPreparationScope:freshPreparationScope),1,preparationToken);
                            if(accountPreparation is not null)await accountPreparation.PrepareForAccountAsync(freshDevice?.Device,requestStages,preparationToken);
                            if(freshDevice is not null)deviceCatalogId=await deviceCatalogue!.RegisterAsync(freshDevice.Device,freshDevice.Used,1,preparationToken);
                            if(route is not null)job.LivePool!.ReportPreparationSuccess(route);break;
                        }
                        catch(Exception error)when(!preparationToken.IsCancellationRequested&&PreparationCanRetry(error))
                        {
                            if(freshDevice is not null){freshDevice.Delete();await freshDevice.DisposeAsync();freshDevice=null;}
                            if(route is not null){ReportPreparationRouteFailure(route,error);usedAddresses.Add(route.Value.Address);route.Dispose();route=null;}
                            Interlocked.Increment(ref devicePreparationFailures);await Task.Delay(Random.Shared.Next(100,501),preparationToken);
                        }
                    }
                    preparationToken.ThrowIfCancellationRequested();await WaitForResumeAsync(job,preparationToken);
                    var address=route?.Value.Address??"";if(address.Length>0)usedAddresses.Add(address);
                    if(route is not null&&!route.CanStartAccount)continue; // Preparation crossed the50s soft cutoff.
                    item=item with{ProxyIndex=route?.Value.CatalogId??-1,DeviceIndex=deviceCatalogId,DeviceUsed=freshDevice is null?0:await freshDevice.BeginUseAsync(preparationToken),DeviceLimit=freshDevice is null?0:1,LastProxyAddress=address};began=freshDevice is not null;if(began)Interlocked.Increment(ref job.DeviceUses);
                    var delay=options.DelayMs>0?options.DelayMs:Random.Shared.Next(options.MinDelayMs,options.MaxDelayMs+1);var request=new AccountVerificationRequest(new(job.SourcePath,item.Row,item.Offset,item.Length),freshDevice?.Device,address,delay,options.Seed,options.SuccessPercent,requestStages)
                    {PreparationStop=job.StopRequested.Token,PreparedAdmission=accountPreparation is not null,RouteIsValid=options.UseProxyFlow?()=>route?.Valid==true:null};
                    AccountVerificationResult verification;var started=Stopwatch.GetTimestamp();using(var scope=requestStages.BeginScope(item.Row,options.ProxyRetryCount+1+deferredAttempt,address))verification=await (session?.VerifyAsync(request,token)??verifier.VerifyAsync(request,token));
                    item=item with{VerificationElapsedMs=item.VerificationElapsedMs+Stopwatch.GetElapsedTime(started).TotalMilliseconds,SrpComputeMicroseconds=checked(item.SrpComputeMicroseconds+verification.SrpComputeMicroseconds)};
                    if(verification.Evidence?.BusinessCode=="PROXY_LEASE_EXPIRED")continue; // No business request was sent.
                    if(route is not null)
                    {
                        if(verification.Evidence?.BusinessCode is "NET_PROXY" or "NET_PROXY_AUTH")
                        {job.LivePool!.Evict(route);Interlocked.Increment(ref proxyEntryFailures);}
                        else if(IsRetryableAccountResult(verification)&&verification.Evidence?.HttpStatus!=503)job.LivePool!.ReportQualityFailure(route);
                        else if(!IsRetryableAccountResult(verification))job.LivePool!.ReportBusinessSuccess(route);
                    }
                    if(IsRetryableAccountResult(verification))verification=verification with{Outcome=AccountOutcome.Timeout};
                    hasBusinessResult=true;
                    var outcome=Array.IndexOf(Categories,verification.Outcome.ToString());if(outcome<4)throw new InvalidOperationException("Verifier returned invalid outcome.");
                    item=item with{Status=outcome,Reason=(byte)(outcome==11?8:0),Evidence=SoftwareDiagnostics.Final(verification)};
                    if(verification.Outcome!=AccountOutcome.Timeout)
                    {
                        // The existing consumer receives the result BEFORE slow device/session cleanup.
                        await Deliver();
                        if(verification.Outcome==AccountOutcome.PasswordCorrect&&accountSuccess is not null&&item.AccountKey is { } key)await accountSuccess.MarkSucceededAsync(key,item.Row,token);
                        return;
                    }
                    item=item with{TimeoutCount=item.TimeoutCount+1};Interlocked.Increment(ref businessTimeouts);if(route is not null&&job.Refill is not null)job.LivePool!.Defer(route);
                    if(trace is not null)await trace.Writer.WriteAsync(new(item.Row,options.ProxyRetryCount+1+deferredAttempt,DateTimeOffset.UtcNow,"DeferredAccountVerification",address,verification.Evidence?.BusinessCode??"BusinessTimeout",item.TimeoutCount<options.DeferredTimeoutLimit,Stopwatch.GetElapsedTime(started).TotalMilliseconds),CancellationToken.None);
                    // v16: every final Timeout (including503) uses another one-use group,
                    // bounded by the existing accumulated timeout limit, never an endless loop.
                    if(item.TimeoutCount>=options.DeferredTimeoutLimit||job.StopRequested.IsCancellationRequested){await Deliver();return;}
                }
                catch(Exception error)when(!deliveryStarted&&!token.IsCancellationRequested&&job.StopRequested.IsCancellationRequested&&error is OperationCanceledException or AccountPreparationStoppedException)
                {
                    // No new business call: preserve the original pending row, not a fabricated recheck.
                    if(hasBusinessResult)await Deliver();return;
                }
                catch(Exception error)when(!deliveryStarted&&!token.IsCancellationRequested&&PreparationCanRetry(error))
                {
                    hasBusinessResult=true;var retryable=IsRetryableAccountException(error);item=item with{Status=retryable?Array.IndexOf(Categories,"Timeout"):Array.IndexOf(Categories,"Other"),Reason=(byte)(SoftwareDiagnostics.IsTimeout(error)?16:12),Evidence=SoftwareDiagnostics.FromException(error)};
                    if(!retryable){await Deliver();return;}
                    item=item with{TimeoutCount=item.TimeoutCount+1};Interlocked.Increment(ref businessTimeouts);if(route is not null){if(IsExplicitProxyFailure(error)){job.LivePool!.Evict(route);Interlocked.Increment(ref proxyEntryFailures);}else if(!IsServiceUnavailable(error))job.LivePool!.ReportQualityFailure(route);}
                    if(item.TimeoutCount>=options.DeferredTimeoutLimit||job.StopRequested.IsCancellationRequested){await Deliver();return;}
                }
                finally
                {
                    if(began)freshDevice?.CompleteUse();if(freshDevice is not null){freshDevice.Delete();await freshDevice.DisposeAsync();}route?.Dispose();
                }
            }
            if(hasBusinessResult||!job.StopRequested.IsCancellationRequested)await Deliver();
        }
        async Task RunDeferredRetries(int concurrency)
        {
            if(deferredTimeouts.IsEmpty||job.StopRequested.IsCancellationRequested)return;
            deferredPhase="末尾重试准备中";PublishPool();
            // Keep the original idle pool and persistent identities intact. Each
            // deferred worker requests its own fresh identity without borrowing them.
            if(options.UseProxyFlow&&job.Refill is not null)job.LivePool!.ResetForFreshBatch();
            deferredPhase="末尾重试中（全新IP/设备/公共头首次使用）";PublishPool();
            var degree=Math.Max(1,Math.Min(concurrency,deferredTimeouts.Count));
            var updates=Channel.CreateBounded<(MockLine Previous,MockLine Updated)>(new BoundedChannelOptions(Math.Max(32,degree*2)){SingleReader=true,FullMode=BoundedChannelFullMode.Wait});
            var updateWriter=Task.Run(async()=>
            {
                try
                {
                    var saved=Interlocked.Read(ref deferredCompleted);
                    void Checkpoint(){var completed=Interlocked.Read(ref deferredCompleted);if(completed!=saved&&clock.ElapsedMilliseconds-lastCommit>=500){Commit("Running");saved=completed;}}
                    while(true)
                    {
                        var ready=updates.Reader.WaitToReadAsync(CancellationToken.None).AsTask();
                        while(!ready.IsCompleted){await Task.WhenAny(ready,Task.Delay(100));Checkpoint();}
                        if(!await ready)break;
                        while(updates.Reader.TryRead(out var pair)){await ApplyDeferredUpdate(pair.Previous,pair.Updated);Checkpoint();}
                    }
                }
                catch(Exception error){updates.Writer.TryComplete(error);AbortTask(error,"DeferredResultWriter");throw;}
            });
            var retryWorkers=Enumerable.Range(0,degree).Select(async slot=>
            {
                // 第二阶段复检同样按 worker 槽位建会话：网关会话名与出口对齐，
                // 且不会落到无槽位会话（-1）那条路径上。
                var session=(verifier as IAccountVerifierSessionFactory)?.CreateSession(slot);
                try
                {
                    while(!job.StopRequested.IsCancellationRequested&&deferredTimeouts.TryDequeue(out var previous))
                    {
                        await WaitForResumeAsync(job,dispatchToken);await RetryDeferredAsync(previous,slot,session,updated=>updates.Writer.WriteAsync((previous,updated),token));
                    }
                }
                catch(OperationCanceledException)when(job.StopRequested.IsCancellationRequested&&!token.IsCancellationRequested){}
                catch(Exception error){AbortTask(error,"DeferredWorker");throw;}
                finally{if(session is not null)await session.DisposeAsync();}
            }).ToArray();
            try{await Task.WhenAll(retryWorkers);}
            finally{updates.Writer.TryComplete();await updateWriter;RebuildCategoryIndexes();}
            deferredPhase=job.StopRequested.IsCancellationRequested?"末尾重试已停止":"末尾重试完成";PublishPool();
        }
        try
        {
            if(options.SkipAfterAccountSuccess)
            {
                var successPath=Path.Combine(job.Folder,"account-success.sqlite");accountSuccess=new(successPath);
            }
            sqlResults=new SqliteResultStore(job.Folder,job.View.Id,options.DebugMode){Observation=orderedObservation};
            records = new FileStream(Path.Combine(job.Folder, "rows.bin"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1024 * 1024);
            if(job.View.VerificationEvidenceVersion>0)evidenceStore=new(job.Folder,false,options.DebugMode);
            if(job.View.VerificationDurationVersion>0)durationIndex=new FileStream(Path.Combine(job.Folder,"verification-ms.idx"),FileMode.CreateNew,FileAccess.Write,FileShare.Read,65536);
            if(job.View.SrpComputeDurationVersion>0)srpComputeIndex=new FileStream(Path.Combine(job.Folder,"srp-compute-us.idx"),FileMode.CreateNew,FileAccess.Write,FileShare.Read,65536);
            if(options.UseDevicePool)deviceIndex=new FileStream(Path.Combine(job.Folder,"devices.idx"),FileMode.CreateNew,FileAccess.Write,FileShare.Read,65536);
            foreach (var category in Categories) categoryStreams.Add(new FileStream(Path.Combine(job.Folder, category + ".idx"), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536));
            var producer = Task.Run(Produce);
            await initialBatchReady.Task.WaitAsync(token);
            var effectiveConcurrency=(int)Math.Min(options.Concurrency,Math.Max(0,Interlocked.Read(ref producedRows)-baseRows));
            lock(sync)job.View=job.View with{Concurrency=effectiveConcurrency};Save(job);
            var workers = Enumerable.Range(0, effectiveConcurrency).Select(PreparedWorker).ToArray(); var writer = WriteResults();
            var finishWorkers = Task.Run(async () =>
            {
                try
                {
                    await Task.WhenAll(workers);
                    // All ordinary provider/proxy/device failures are restarted inside
                    // PreparedWorker. Reaching here means EOF or explicit cancellation.
                }
                finally { output.Writer.TryComplete(); }
            });
            await Task.WhenAll(producer, finishWorkers, writer);
            token.ThrowIfCancellationRequested();var stopped=job.StopRequested.IsCancellationRequested;if (!stopped&&committed != job.View.TotalBytes) throw new InvalidDataException("Uncommitted result gap.");
            if(!stopped)await RunDeferredRetries(effectiveConcurrency);
            stopped=job.StopRequested.IsCancellationRequested;
            await DrainSidecars();sqlResults?.Flush();evidenceStore?.Flush(true);deviceIndex?.Flush(true);durationIndex?.Flush(true);records.Flush(true); foreach (var stream in categoryStreams) stream.Flush(true);
            var stopMessage=stopped?(preparationStoppedRows==0&&unreturnedRows==0
                ?"停止完成：已停止领取新账号，停止前已领取的账号均已完成并入库。"
                :$"停止完成：已返回处理结果{rows-preparationStoppedRows-unreturnedRows}行；用户停止未验证{preparationStoppedRows}行；未回传占位{unreturnedRows}行。已保存可导出结果，请重跑未完成行。") : "";
            if(stopped&&Interlocked.Read(ref deferredQueued)>Interlocked.Read(ref deferredCompleted)&&preparationStoppedRows==0&&unreturnedRows==0)stopMessage="停止完成：已停止新业务，第一阶段结果已保存。";
            if(stopped&&Interlocked.Read(ref deferredQueued)>0)stopMessage+=$" 第二阶段已复检{Interlocked.Read(ref deferredCompleted)}/{Interlocked.Read(ref deferredQueued)}行，未复检{Interlocked.Read(ref deferredQueued)-Interlocked.Read(ref deferredCompleted)}行保留原结果。";
            Commit(stopped?"Cancelled":"Completed",stopMessage);
        }
        catch (Exception error)
        {
            var userStop=job.StopRequested.IsCancellationRequested;
            if(Volatile.Read(ref terminalFailure) is null&&(!userStop||error is not OperationCanceledException))
            {
                var actual=job.Cancellation.IsCancellationRequested&&error is OperationCanceledException
                    ?new OperationCanceledException("宿主关闭或内部取消了任务（非用户停止）。",error):error;
                Interlocked.CompareExchange(ref terminalFailure,new(actual,"TaskCoordinator"),null);
            }
            if(Volatile.Read(ref terminalFailure) is { } primary)LogTerminalFailure(primary.Error,primary.Origin);
            // Even a broken sidecar must not skip the terminal error log/save.
            try{await DrainSidecars();}
            catch(Exception sidecarError)
            {
                AbortTask(sidecarError,"SidecarDrain");
                if(sidecarError is not OperationCanceledException)LogTerminalFailure(sidecarError,"SidecarDrain");
            }
            var observed=Volatile.Read(ref terminalFailure);
            var cancelled=userStop&&observed is null;
            var cause=observed?.Error??error;
            if(!cancelled)LogTerminalFailure(cause,observed?.Origin??"TaskCoordinator");
            var terminal=cancelled?"任务已按用户请求停止；已保留连续可导出的结果。":DescribeSimulationFailure(cause);
            if(errorLogWriteFailure.Length>0)terminal+="；errors.txt写入失败："+errorLogWriteFailure;
            try{Commit(cancelled?"Cancelled":"Failed",terminal,cause);}
            catch(Exception saveError)
            {
                AbortTask(saveError,"TerminalPersistence");LogTerminalFailure(saveError,"TerminalPersistence");
                var returned=Math.Max(rows,Interlocked.Read(ref finishedRows));
                lock(sync)job.View=job.View with{State="Failed",Error=terminal+"；终态保存失败："+SafeTerminalMessage(saveError),RowsCommitted=rows,RowsFinished=returned,RowsClaimed=Interlocked.Read(ref dequeuedRows),ResultsAwaitingCommit=Math.Max(0,returned-rows)};
                WriteTerminalDiagnostics("Failed",job.View.Error,cause);
            }
        }
        finally
        {
            var cleanupFailures=new List<Exception>();
            async Task Cleanup(Func<Task> action,string origin)
            {
                try{await action();}
                catch(Exception cleanupError)
                {
                    if(cleanupError is OperationCanceledException&&token.IsCancellationRequested)return;
                    AbortTask(cleanupError,origin);LogTerminalFailure(cleanupError,origin);cleanupFailures.Add(cleanupError);
                }
            }
            preparationWatcherStop.Cancel();preparationStop.Cancel();await Cleanup(()=>preparationWatcher,"PreparationWatcher");
            refillStop.Cancel();trace?.Writer.TryComplete();await Cleanup(()=>refiller,"ProxyRefiller");await Cleanup(()=>traceWriter,"AttemptTraceCleanup");
            rateStop.Cancel();await Cleanup(()=>speedPublisher,"SpeedPublisher");await Cleanup(()=>debugSnapshotLoop,"DebugSnapshots");
            if(accountSuccess is not null)await Cleanup(()=>accountSuccess.DisposeAsync().AsTask(),"AccountSuccessCleanup");
            if(deviceCatalogue is not null)await Cleanup(()=>deviceCatalogue.CompleteAsync(),"DeviceCatalogueCleanup");
            // Dispose the result/error stream last, so every earlier cleanup failure
            // can still append to errors.txt without fighting another file handle.
            foreach(var stream in categoryStreams)await Cleanup(()=>{stream.Dispose();return Task.CompletedTask;},"CategoryCleanup");
            await Cleanup(()=>{evidenceStore?.Dispose();return Task.CompletedTask;},"EvidenceCleanup");
            foreach(var stream in new[]{deviceIndex,durationIndex,srpComputeIndex,records})await Cleanup(()=>{stream?.Dispose();return Task.CompletedTask;},"ResultStreamCleanup");
            var savedSql=sqlResults;sqlResults=null;await Cleanup(()=>{savedSql?.Dispose();return Task.CompletedTask;},"SqliteCleanup");
            if(cleanupFailures.Count>0)
            {
                var primary=Volatile.Read(ref terminalFailure)!;var returned=Math.Max(rows,Interlocked.Read(ref finishedRows));
                lock(sync)job.View=job.View with{State="Failed",Error=DescribeSimulationFailure(primary.Error),RowsCommitted=rows,RowsFinished=returned,RowsClaimed=Interlocked.Read(ref dequeuedRows),ResultsAwaitingCommit=Math.Max(0,returned-rows)};
                WriteTerminalDiagnostics("Failed",job.View.Error,primary.Error);
                try{Save(job);}catch(Exception saveError){LogTerminalFailure(saveError,"CleanupTerminalSave");}
            }
            OrderedCommitSample? finalOrderedSnapshot=null;
            try{finalOrderedSnapshot=job.StallOrderedCounters?.Invoke();}catch{/* Diagnostic projection must not fail task cleanup. */}
            lock(sync)
            {
                job.StallOrderedCounters=finalOrderedSnapshot is null?null:FreezeOrderedCounters(finalOrderedSnapshot);
                job.RequestStages=null;job.StallDequeued=null;job.StallCounters=null;job.StallResultQueueCount=null;job.LiveStages=null;
                if(!gateReleased)ReleaseSimulationGate(job);job.Finalizing=false;
            }
            // Do not clear a newer task's sideband callback if a new task started
            // while this task was draining its asynchronous cleanup.
            Interlocked.CompareExchange(ref sidebandCapture,null,liveSidebandCapture);
            // 任务结束：没用尽的设备留在池里，下一次任务的线程直接从池里取，不再走注册流程。
            // 次数用尽/失效的句柄在归还时就已经被淘汰；清理数据与历史清理仍会调用
            // ClearIdleAsync/AbandonAsync 把槽位还给注册器。
            // 若上一次留下了未归还的句柄，下一次 Configure 会失败，那里会重建池并 AbandonAsync。
        }
    }
}
