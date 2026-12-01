using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Node.Contracts;
using Node.Engine.Verification;

namespace Node.Engine;

public sealed partial class DataFileWorkspace
{
    public DataFileView StartSimulation(string owner, string sourceId, FileSimulationRequest options, IReadOnlyList<ProxyPoolNode>? proxyNodes = null, Func<CancellationToken,Task<IReadOnlyList<ProxyPoolNode>>>? refill = null)
    {
        // This budget applies only to the local simulator, not the proxy concurrency setting.
        if (options.Concurrency is < 1 or > 8192 || options.DelayMs is < 0 or > 60000 || options.MinDelayMs is < 1 or > 60000 || options.MaxDelayMs < options.MinDelayMs || options.MaxDelayMs > 60000 || options.SuccessPercent is < 0 or > 100)
            throw new ArgumentException("Mock concurrency 1..8192, delay 1..60000ms, success 0..100%.");
        if(options.DeviceCooldownSeconds is <0 or >3600)throw new ArgumentException("设备冷却秒数必须为0..3600，0表示关闭。");
        if(options.DeviceMaxUses<1)throw new ArgumentException("设备使用次数必须为正整数。");
        if(options.ProxyTtlSeconds is <1 or >3600)throw new ArgumentException("IP TTL无效。");
        if (options.ProxyTimeoutSeconds is < 1 or > 60 || options.ProxyRetryCount is < 0 or > 5) throw new ArgumentException();
        if (options.UseProxyFlow && (proxyNodes is null || proxyNodes.Count == 0 || proxyNodes.Any(p => p.ProxyKind != ProxyKind.Socks5 || !Uri.TryCreate("socks5://" + p.Address, UriKind.Absolute, out var u) || u.Port is < 1 or > 65535))) throw new ArgumentException("SOCKS5 pool is required.");
        var plan = options.UseProxyFlow ? new ProxySlotPlan(options.Concurrency, proxyNodes!.Count) : null;
        var source = Find(owner, sourceId);
        if(source.View.ValidationStarted)throw new InvalidOperationException("历史/已启动任务仅可查看和导出，不支持重新校验；请选择新的TXT输入。");
        VerifySource(source);
        if (source.View.State == "Running" || !scanGate.Wait(0)) throw new InvalidOperationException("A file task is running.");
        try
        {
            var id = Guid.NewGuid().ToString("N");var created=DateTimeOffset.UtcNow;var local=created.ToOffset(TimeSpan.FromHours(8));var relative=Path.Combine("tasks",local.ToString("yyyy-MM-dd"),local.ToString("HH-mm-ss-fff")+"_"+id);var folder=Path.Combine(Path.GetDirectoryName(root)!,relative);Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder,"README.txt"),"历史任务结果（只读，不支持重新校验）\n时间目录按UTC+8命名。job.json为任务元数据，rows.bin和*.idx为结果索引，调试开启时有attempts.jsonl/idx。\n原始TXT未复制；预览和导出仍需原文件保持原位且内容不变。请通过程序历史任务查看、筛选和导出，不要手动修改索引。\n");
            ExpiringProxyPool? livePool=null;
            if(options.UseProxyFlow)
            {
                var target=Math.Min(8192,Math.Max(options.Concurrency,proxyNodes!.Count));var selected=proxyNodes.Take(target).ToArray();var ids=history.RegisterProxies(owner,id,selected);
                livePool=new(target,options.ProxyTtlSeconds);livePool.Merge(selected.Select((node,i)=>new LiveProxyEntry(node.Address,ids[i])).ToArray(),livePool.Timestamp-(long)(Math.Max(0,options.InitialProxyAgeMs)/1000d*TimeProvider.System.TimestampFrequency));
            }
            var job = new Job { RunOptions=options,Owner = owner, Folder = folder, SourcePath = source.SourcePath, ModifiedTicks = source.ModifiedTicks,
                Devices=options.UseDevicePool?DevicePoolFor(owner,options.Concurrency,options.DeviceCooldownSeconds):null,
                Cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token), LivePool=livePool,Refill=refill, ProxyNodes = options.UseProxyFlow ? proxyNodes!.Select(p => p with { }).ToList() : [],
                View = new() { ResumeVersion=1,WebReviewContractVersion=2,UseDevicePool=options.UseDevicePool,DeviceIndexVersion=options.UseDevicePool?1:0,SkipAfterAccountSuccess=options.SkipAfterAccountSuccess,VerificationEvidenceVersion=1,DeviceMaxUses=options.UseDevicePool?options.DeviceMaxUses:0,Id = id, Name = source.View.Name, Source = source.View.Source, State = "Running",CreatedUtc=created.ToString("O"),ResultDirectory=relative, Mode = options.UseProxyFlow ? "ProxyGreetingMock_NoConnectTarget_NoGoogle" : "LocalMock_AccountPassword_NoNetwork", ProxyFlow = options.UseProxyFlow, ProxyNodeCount = options.UseProxyFlow ? proxyNodes!.Count : 0,
                    ProxyActiveNodeCount=plan?.ActiveNodes??0,ProxySlotsPerNodeMin=plan?.Minimum??0,ProxySlotsPerNodeMax=plan?.Maximum??0,ProxyAssignmentVersion=options.UseProxyFlow?2:0,DebugMode=options.DebugMode,ProxyTtlSeconds=options.ProxyTtlSeconds,ProxyPoolTarget=livePool?.Target??0,ProxyPoolAvailable=livePool?.Snapshot().Available??0,
                    TotalBytes = source.View.TotalBytes, TotalRows = source.View.TotalRows, RowsRead=0, PreflightBytes=source.View.PreflightBytes, PreflightRows=source.View.PreflightRows,HeaderEncoding=source.View.HeaderEncoding,DetectedRecordFormat=source.View.DetectedRecordFormat,SpeedAverageSeconds=1, Counts = Categories.ToDictionary(c => c, _ => 0L), Concurrency = options.Concurrency,
                    MockDelayMs = options.DelayMs, MockMinDelayMs = options.DelayMs > 0 ? options.DelayMs : options.MinDelayMs, MockMaxDelayMs = options.DelayMs > 0 ? options.DelayMs : options.MaxDelayMs, MockSuccessPercent = options.SuccessPercent, MockSeed = options.Seed, RowFormatValidation=options.ValidateRowFormat, QueueCapacity = options.Concurrency * 2,
                    ProcessorCount = Environment.ProcessorCount } };
            job.DeviceBaseline=job.Devices?.Snapshot();
            job.View=job.View with{DeviceCooldownMs=job.Devices?.CooldownMilliseconds??0,RequestStageTimeoutSeconds=options.ProxyTimeoutSeconds};
            lock (sync) { jobs[owner + ":" + id] = job; Save(job); Store(Path.Combine(OwnerRoot(owner), "current.json"), id); }
            job.Runner = Task.Run(() => SimulateAsync(job, options)); return job.View;
        }
        catch { scanGate.Release(); throw; }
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
    private static string MockDetail(int code) => code switch
    {
        1 => "代理连接/协商失败（历史记录归超时）", 2 => "代理连接超时", 3 => "空行（归其他）", 4 => "UTF-8错误（归其他）", 5 => "行过长（归其他）", 6 => "格式错误（归其他）", 7 => "随机模拟超时（历史记录）", 8 => "随机模拟其他", 9 => "代理池无可用入口（非超时）", 10 => "SOCKS5协商拒绝（非超时）", 11 => "代理连接失败（非超时）", 12 => "代理读写失败（非超时）", 14=>"代理连接超时（TCP连接）",15=>"代理连接超时（SOCKS5协商）",16=>"验证阶段超时", _ => ""
    };
    private static async Task<TcpClient> OpenMockProxyAsync(string address, int timeoutSeconds, int retries, CancellationToken token, Action attempt, Action succeeded,Action<string>? stage=null)
    {
        var endpoint=new Uri("socks5://"+address);
        for(var i=0;;i++)
        {
            token.ThrowIfCancellationRequested();var client=new TcpClient();
            try
            {
                stage?.Invoke("TCPConnect");attempt();
                using(var connect=CancellationTokenSource.CreateLinkedTokenSource(token)){connect.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));await client.ConnectAsync(endpoint.Host,endpoint.Port,connect.Token);}
                stage?.Invoke("SOCKS5Handshake");using var handshake=CancellationTokenSource.CreateLinkedTokenSource(token);handshake.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));var stream=client.GetStream();await stream.WriteAsync(new byte[]{5,1,0},handshake.Token);var reply=new byte[2];await stream.ReadExactlyAsync(reply,handshake.Token);
                if(reply[0]!=5||reply[1]!=0)throw new InvalidDataException("SOCKS5 no-auth negotiation rejected.");
                succeeded();return client; // NO CONNECT command or destination traffic.
            }
            catch(Exception e) when (!token.IsCancellationRequested && i<retries && e is SocketException or IOException or OperationCanceledException){client.Dispose();}
            catch{client.Dispose();throw;}
        }
    }
    private static readonly VerificationEvidence AccountAlreadySucceeded=new(null,"ACCOUNT_ALREADY_SUCCEEDED","未执行","该账号已验证成功，已跳过");
    private readonly record struct MockLine(long Row, long Offset, long Length, long Span, int Status, byte Reason = 0, int ProxyIndex = -1, int DeviceIndex = 0,int DeviceUsed=0,int DeviceLimit=0,VerificationEvidence? Evidence=null,AccountKey? AccountKey=null);
    private async Task SimulateAsync(Job job, FileSimulationRequest options,bool resume=false)
    {
        var baseRows=resume?job.View.RowsCommitted:0;var baseBytes=resume?job.View.BytesRead:0;var baseElapsed=resume?job.View.ElapsedMs:0;
        using var failure = CancellationTokenSource.CreateLinkedTokenSource(job.Cancellation!.Token);
        var token = failure.Token; var capacity = options.Concurrency * 2;
        AccountSuccessIndex? accountSuccess=null;
        var requestStages=new RequestStageRunner(TimeSpan.FromSeconds(options.ProxyTimeoutSeconds));RequestStageTimeoutException? registrationTimeout=null;
        var deviceCatalogue=options.UseDevicePool?new DeviceCatalogue(history,job.Owner,job.View.Id,capacity):null;
        var trace=options.DebugMode?Channel.CreateBounded<ProxyAttemptTrace>(new BoundedChannelOptions(capacity){SingleReader=true,FullMode=BoundedChannelFullMode.Wait}):null;
        long tracesWritten=0;
        var providerAttempt=0;
        using var refillStop=CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task RefillAsync()
        {
            if(job.LivePool is null||job.Refill is null)return;
            try{while(true){await Task.Delay(1000,refillStop.Token);await WaitForResumeAsync(job,refillStop.Token);if(!job.LivePool.NeedsRefill)continue;job.LivePool.BeginRefill();var stamp=job.LivePool.Timestamp;providerAttempt++;
                try{var batch=await job.Refill(refillStop.Token);refillStop.Token.ThrowIfCancellationRequested();var selected=batch.Take(job.LivePool.Target).ToArray();var ids=history.RegisterProxies(job.Owner,job.View.Id,selected);job.LivePool.Merge(selected.Select((node,i)=>new LiveProxyEntry(node.Address,ids[i])).ToArray(),stamp);if(trace is not null)await trace.Writer.WriteAsync(new(0,providerAttempt,DateTimeOffset.UtcNow,"ProxyExtraction","","ImportedEntries:"+selected.Length,false,0),refillStop.Token);}
                catch(OperationCanceledException)when(refillStop.IsCancellationRequested){break;}
                catch(Exception error){job.LivePool.RefillFailed("补池失败；保留未过期入口，缺口等待下一秒补充。");if(trace is not null)await trace.Writer.WriteAsync(new(0,providerAttempt,DateTimeOffset.UtcNow,"ProxyExtraction","","Failed:"+error.GetType().Name,true,0),refillStop.Token);}
            }}catch(OperationCanceledException)when(refillStop.IsCancellationRequested){}
        }
        var refiller=RefillAsync();

        async Task WriteTraceAsync()
        {
            if(trace is null)return;
            try
            {
                await using var stream=new FileStream(Path.Combine(job.Folder,"attempts.jsonl"),resume?FileMode.OpenOrCreate:FileMode.CreateNew,FileAccess.Write,FileShare.Read,65536,true);
                await using var offsets=new FileStream(Path.Combine(job.Folder,"attempts.idx"),resume?FileMode.OpenOrCreate:FileMode.CreateNew,FileAccess.Write,FileShare.Read,65536,true);
                var jsonOptions=new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);var indexBytes=new byte[8];var newline=new byte[]{10};long written=resume?offsets.Length/8:0;if(resume){stream.Position=stream.Length;offsets.Position=offsets.Length;}var lastFlush=Stopwatch.GetTimestamp();
                async Task Flush(){await stream.FlushAsync();await offsets.FlushAsync();Interlocked.Exchange(ref tracesWritten,written);lastFlush=Stopwatch.GetTimestamp();}
                await foreach(var item in trace.Reader.ReadAllAsync())
                {
                    BinaryPrimitives.WriteInt64LittleEndian(indexBytes,stream.Position);await offsets.WriteAsync(indexBytes);var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(item,jsonOptions);await stream.WriteAsync(bytes);await stream.WriteAsync(newline);written++;
                    if(Stopwatch.GetElapsedTime(lastFlush).TotalMilliseconds>=500)await Flush();
                }
                await Flush();stream.Flush(true);offsets.Flush(true);
            }
            catch(Exception error){trace.Writer.TryComplete(error);failure.Cancel();throw;}
        }
        var traceWriter=WriteTraceAsync();
        if(trace is not null&&options.UseProxyFlow)trace.Writer.TryWrite(new(0,0,DateTimeOffset.UtcNow,"InitialProxyExtraction","","ImportedEntries:"+job.View.ProxyPoolAvailable,false,options.InitialProxyAgeMs));
        async Task DrainSidecars(){if(accountSuccess is not null)await accountSuccess.DisposeAsync();if(deviceCatalogue is not null)await deviceCatalogue.CompleteAsync();refillStop.Cancel();await refiller;trace?.Writer.TryComplete();await traceWriter;}
        void PublishPool()
        {
            PublishDevices(job);if(accountSuccess is not null)lock(sync)job.View=job.View with{AccountsSucceeded=accountSuccess.SucceededAccounts,AccountSuccessWriteMs=accountSuccess.WriteMilliseconds,AccountSuccessWritten=accountSuccess.WrittenAccounts,AccountSuccessPendingPeak=accountSuccess.PendingPeak};
            if(job.LivePool is null)return;var pool=job.LivePool.Snapshot();lock(sync)job.View=job.View with{ProxyNodeCount=pool.Available,ProxyPoolAvailable=pool.Available,ProxyPoolTarget=pool.Target,ProxyPoolExpired=pool.Expired,ProxyPoolEvicted=pool.Evicted,ProxyPoolRefills=pool.Refills,ProxyPoolState=pool.State,ProxyPoolError=pool.Error,DebugAttemptsWritten=Interlocked.Read(ref tracesWritten)};
        }
        var input = Channel.CreateBounded<MockLine>(new BoundedChannelOptions(capacity) { SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        var output = Channel.CreateBounded<MockLine>(new BoundedChannelOptions(capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        using var window = new SemaphoreSlim(capacity, capacity);
        using var process = Process.GetCurrentProcess(); var initialCpu = process.TotalProcessorTime.TotalMilliseconds;
        var clock = Stopwatch.StartNew(); long rows = baseRows, producedRows=baseRows, committed = baseBytes, readTicks = 0, scanTicks = 0, commitTicks = 0;
        var counts = Categories.Select(c=>resume?job.View.Counts.GetValueOrDefault(c):0L).ToArray(); long handshakeAttempts = 0, handshakes = 0; long waitTicks = 0, waits = 0; var scheduledMin = int.MaxValue; var scheduledMax = 0; var inFlight = 0; var peak = 0; var reorderPeak = 0; var sha = "";
        var heapPeak = GC.GetTotalMemory(false); long wsPeak = 0; double cpuPeak = 0, lastCpu = initialCpu; long lastSample = 0;
        FileStream? records = null;FileStream? deviceIndex=null;VerificationEvidenceStore? evidenceStore=null; var categoryStreams = new List<FileStream>(); var lastCommit = 0L; var gateReleased = false;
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
                        if(rate.TrySample(clock.ElapsedMilliseconds,job.View.RowsCommitted-baseRows))job.View=job.View with{CurrentRowsPerSecond=rate.Current,CurrentSpeedSampleMs=rate.SampleAtMs,CurrentSpeedWindowMs=rate.WindowMs,CurrentSpeedSampleRows=baseRows+rate.SampleRows};
                    }
                }
            }
            catch(OperationCanceledException)when(rateStop.IsCancellationRequested){}
        }
        var speedPublisher=PublishSpeedAsync();
        void PublishReadRows()
        {
            lock(sync)if(job.View.State=="Running")job.View=job.View with{RowsRead=Math.Max(job.View.RowsRead??0,Math.Max(job.View.RowsCommitted,Math.Min(Interlocked.Read(ref producedRows),job.View.RowsCommitted+capacity)))};
        }
        void Commit(string state, string error = "")
        {
            var start = Stopwatch.GetTimestamp(); evidenceStore?.Flush();deviceIndex?.Flush();records?.Flush(); foreach (var f in categoryStreams) f.Flush(); commitTicks += Stopwatch.GetTimestamp() - start;
            process.Refresh(); var cpu = process.TotalProcessorTime.TotalMilliseconds; var elapsed = clock.Elapsed.TotalMilliseconds; var sampleMs = elapsed - lastSample;
            var current = sampleMs > 0 ? (cpu - lastCpu) / sampleMs / Environment.ProcessorCount * 100 : 0;
            if (sampleMs >= 250) { cpuPeak = Math.Max(cpuPeak, current); lastCpu = cpu; lastSample = (long)elapsed; }
            heapPeak = Math.Max(heapPeak, GC.GetTotalMemory(false)); wsPeak = Math.Max(wsPeak, process.WorkingSet64);
            PublishPool();
            lock (sync)
            {
                job.View = job.View with { State = state,Paused=state=="Running"&&job.PauseSignal is not null, Error = error, BytesRead = committed, RowsCommitted = rows, AccountSuccessRebuildFromRow=accountSuccess?.RebuildFromRow(rows)??rows+1, RowsRead=Math.Max(rows,Interlocked.Read(ref producedRows)), TotalRows = state == "Completed" ? rows : job.View.TotalRows,
                    Counts = Categories.Select((c, i) => (c, i)).ToDictionary(p => p.c, p => counts[p.i]), Sha256 = state == "Completed" ? sha : "",
                    ElapsedMs = baseElapsed+(long)elapsed,ChecksumScope=baseBytes==0?"FullSource":"NotRecomputedAfterResume", ReadMs = Interlocked.Read(ref readTicks) * 1000d / Stopwatch.Frequency,
                    ScanMs = Interlocked.Read(ref scanTicks) * 1000d / Stopwatch.Frequency, CommitMs = commitTicks * 1000d / Stopwatch.Frequency,
                    CurrentRowsPerSecond = state=="Running"?rate.Current:0,CurrentSpeedSampleMs=rate.SampleAtMs,CurrentSpeedWindowMs=rate.WindowMs,CurrentSpeedSampleRows=baseRows+rate.SampleRows, RowsPerSecond = baseElapsed+elapsed > 0 ? rows * 1000 / (baseElapsed+elapsed) : 0, MiBPerSecond = baseElapsed+elapsed > 0 ? committed / 1048576d * 1000 / (baseElapsed+elapsed) : 0,
                    PeakManagedBytes = heapPeak, WorkingSetBytes = process.WorkingSet64, PeakWorkingSetBytes = wsPeak, ResultIndexBytes = rows * (40+(options.UseDevicePool?12:0)+(job.View.VerificationEvidenceVersion>0?8:0)),
                    ProxyHandshakeAttempts = Interlocked.Read(ref handshakeAttempts), ProxyHandshakeSucceeded = Interlocked.Read(ref handshakes), InFlight = Volatile.Read(ref inFlight), PeakInFlight = Volatile.Read(ref peak), ReorderPeak = reorderPeak,
                    ScheduledDelayMinMs = scheduledMin == int.MaxValue ? 0 : scheduledMin, ScheduledDelayMaxMs = scheduledMax,
                    MeanObservedWaitMs = Interlocked.Read(ref waits) > 0 ? Interlocked.Read(ref waitTicks) * 1000d / Stopwatch.Frequency / Interlocked.Read(ref waits) : 0,
                    CpuTotalMs = cpu - initialCpu, CpuCurrentPercent = current, CpuAveragePercent = elapsed > 0 ? (cpu - initialCpu) / elapsed / Environment.ProcessorCount * 100 : 0,
                    CpuPeakPercent = cpuPeak, EffectiveCpuCores = elapsed > 0 ? (cpu - initialCpu) / elapsed : 0, ProcessThreads = process.Threads.Count };
                Save(job);
                if (state != "Running") { scanGate.Release(); gateReleased = true; }
            }
            lastCommit = clock.ElapsedMilliseconds;
            if (state == "Running" && new DriveInfo(Path.GetPathRoot(job.Folder)!).AvailableFreeSpace < 1024L * 1024 * 1024) throw new IOException("Disk low-water stop.");
        }
        async Task Produce()
        {
            try
            {
                using var accountKeys=options.SkipAfterAccountSuccess?new AccountKeyReader():null;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); var strict = new UTF8Encoding(false, true);
                var block = new byte[1024 * 1024]; var line = new byte[MaximumLineBytes]; long position = baseBytes, offset = baseBytes, length = 0, number = baseRows; var cr = false;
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
                    await WaitForResumeAsync(job,token);await window.WaitAsync(token);
                    var accountKey=accountKeys is not null&&status==0?accountKeys.Read(line.AsSpan(0,(int)length),number==0):null;
                    await input.Writer.WriteAsync(new(++number, offset, length, length + delimiter, status,AccountKey:accountKey), token);
                    Interlocked.Exchange(ref producedRows,number);
                    if(number%256==0||window.CurrentCount==0)PublishReadRows();
                    offset = position; length = 0;
                }
                VerifySource(job);
                using var source = new FileStream(job.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, block.Length, FileOptions.SequentialScan);source.Position=baseBytes;
                while (true)
                {
                    token.ThrowIfCancellationRequested(); var stamp = Stopwatch.GetTimestamp(); var n = source.Read(block); Interlocked.Add(ref readTicks, Stopwatch.GetTimestamp() - stamp);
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
                VerifySource(job); sha = baseBytes==0?Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant():""; PublishReadRows(); input.Writer.TryComplete();
            }
            catch (Exception e) { input.Writer.TryComplete(e); failure.Cancel(); throw; }
        }
        MockLine Skip(MockLine item)=>item with{Status=Array.IndexOf(Categories,"Skipped"),Reason=0,ProxyIndex=-1,DeviceIndex=0,DeviceUsed=0,DeviceLimit=0,Evidence=AccountAlreadySucceeded};
        async Task Worker(int slot)
        {
            DevicePool.Lease? held=null;var deviceCatalogId=0;
            async ValueTask ReleaseDevice()
            {
                var released=held;var catalog=deviceCatalogId;held=null;deviceCatalogId=0;if(released is null)return;
                try{if(catalog>0)await deviceCatalogue!.UpdateAsync(catalog,released.Used);}finally{await released.DisposeAsync();}
            }
            try
            {
                while(await input.Reader.WaitToReadAsync(token))
                {
                    await WaitForResumeAsync(job,token);
                    if(!input.Reader.TryRead(out var received))continue;
                    var item=received with{DeviceIndex=deviceCatalogId,DeviceUsed=held?.Used??0,DeviceLimit=held is null?0:options.DeviceMaxUses};var result=item.Status==0?item:item with{Status=11,Reason=(byte)(item.Status==6?6:item.Status+2)};
                    if(item.Status==0)
                    {
                        if(accountSuccess is not null&&item.AccountKey is { } key&&accountSuccess.FindSuccess(key) is var known&&known>0){await output.Writer.WriteAsync(Skip(item),token);continue;}
                        if(job.Devices is not null&&(held is null||!held.CanUse))
                        {
                            await ReleaseDevice();held=await job.Devices.RentAsync(new(job.Owner,job.View.Id,slot,requestStages),options.DeviceMaxUses,token);
                            deviceCatalogId=await deviceCatalogue!.RegisterAsync(held.Device,held.Used,options.DeviceMaxUses,token);
                        }
                        if(held is not null)await held.WaitUntilReadyAsync(token);
                        await WaitForResumeAsync(job,token);
                        if(accountSuccess is not null&&item.AccountKey is { } readyKey&&accountSuccess.FindSuccess(readyKey) is var readyLine&&readyLine>0){await output.Writer.WriteAsync(Skip(item),token);continue;}
                        item=item with{DeviceIndex=deviceCatalogId,DeviceUsed=held?.Used??0,DeviceLimit=held is null?0:options.DeviceMaxUses};
                        var active=Interlocked.Increment(ref inFlight);int old;do{old=Volatile.Read(ref peak);if(old>=active)break;}while(Interlocked.CompareExchange(ref peak,active,old)!=old);
                        try
                        {
                            for(var attempt=0;;attempt++)
                            {
                                await WaitForResumeAsync(job,token);
                                ExpiringProxyPool.Lease? lease=null;TcpClient? proxy=null;var begin=Stopwatch.GetTimestamp();var stage="AcquireProxy";
                                try
                                {
                                    if(options.UseProxyFlow){do{lease=await job.LivePool!.AcquireAsync(token,job.Refill is not null);if(lease.Valid)break;lease.Dispose();lease=null;}while(true);item=item with{ProxyIndex=lease.Value.CatalogId};proxy=await OpenMockProxyAsync(lease.Value.Address,options.ProxyTimeoutSeconds,0,token,()=>Interlocked.Increment(ref handshakeAttempts),()=>Interlocked.Increment(ref handshakes),value=>stage=value);}
                                    if(trace is not null&&options.UseProxyFlow)await trace.Writer.WriteAsync(new(item.Row,attempt+1,DateTimeOffset.UtcNow,stage,lease!.Value.Address,"Connected",false,Stopwatch.GetElapsedTime(begin).TotalMilliseconds),CancellationToken.None);
                                    var delay=options.DelayMs>0?options.DelayMs:Random.Shared.Next(options.MinDelayMs,options.MaxDelayMs+1);int prior;
                                    do{prior=Volatile.Read(ref scheduledMin);if(prior<=delay)break;}while(Interlocked.CompareExchange(ref scheduledMin,delay,prior)!=prior);
                                    do{prior=Volatile.Read(ref scheduledMax);if(prior>=delay)break;}while(Interlocked.CompareExchange(ref scheduledMax,delay,prior)!=prior);
                                    await WaitForResumeAsync(job,token);stage="AccountVerification";begin=Stopwatch.GetTimestamp();
                                    token.ThrowIfCancellationRequested();
                                    if(accountSuccess is not null&&item.AccountKey is { } finalKey&&accountSuccess.FindSuccess(finalKey) is var finalLine&&finalLine>0){result=Skip(item);break;}
                                    if(held is not null){item=item with{DeviceUsed=held.BeginUse()};Interlocked.Increment(ref job.DeviceUses);}
                                    AccountVerificationResult verification;
                                    var request=new AccountVerificationRequest(new(job.SourcePath,item.Row,item.Offset,item.Length),held?.Device,lease?.Value.Address??"",delay,options.Seed,options.SuccessPercent,requestStages);
                                    try{verification=await verifier.VerifyAsync(request,token);}
                                    finally{held?.CompleteUse();}
                                    if(verification.RetireDevice)held?.Invalidate();
                                    // Primary device use ends HERE. Web uses its own HTTP session,
                                    // not a device, and device cooldown overlaps the Web phase.
                                    if(WebReviewCoordinator.Required(verification))
                                    {
                                        proxy?.Dispose();proxy=null;
                                        verification=await webReview.ReviewAsync(new(request.Record,request.ProxyAddress,request.Stages,verification),token);
                                    }
                                    Interlocked.Add(ref waitTicks,Stopwatch.GetTimestamp()-begin);Interlocked.Increment(ref waits);
                                    if(verification.Outcome==AccountOutcome.PasswordCorrect&&accountSuccess is not null&&item.AccountKey is { } successfulKey)await accountSuccess.MarkSucceededAsync(successfulKey,item.Row,token);
                                    await WaitForResumeAsync(job,token);var outcome=Array.IndexOf(Categories,verification.Outcome.ToString());if(outcome<4)throw new InvalidOperationException("Verifier returned invalid outcome.");result=item with{Status=outcome,Reason=(byte)(outcome==11?8:0),Evidence=verification.Evidence};
                                    if(trace is not null)await trace.Writer.WriteAsync(new(item.Row,attempt+1,DateTimeOffset.UtcNow,"MockResult",lease?.Value.Address??"",Categories[outcome],false,Stopwatch.GetElapsedTime(begin).TotalMilliseconds),CancellationToken.None);break;
                                }
                                catch(Exception error)when(error is SocketException or IOException or InvalidDataException or OperationCanceledException or RequestStageTimeoutException)
                                {
                                    if(lease is not null&&!token.IsCancellationRequested&&stage is "TCPConnect" or "SOCKS5Handshake")job.LivePool!.Evict(lease);
                                    var timedOut=error is RequestStageTimeoutException or OperationCanceledException || error is SocketException { SocketErrorCode: SocketError.TimedOut };
                                    var retry=!token.IsCancellationRequested&&stage!="AccountVerification"&&attempt<options.ProxyRetryCount;var code=error is SocketException socket?"Socket:"+socket.SocketErrorCode:error is OperationCanceledException?(token.IsCancellationRequested?"Cancelled":"Timeout"):"SOCKS5/IO";
                                    if(trace is not null)await trace.Writer.WriteAsync(new(item.Row,attempt+1,DateTimeOffset.UtcNow,stage,lease?.Value.Address??"",code,retry,Stopwatch.GetElapsedTime(begin).TotalMilliseconds),CancellationToken.None);
                                    token.ThrowIfCancellationRequested();if(retry)continue;
                                    // Refusal, protocol rejection and pool exhaustion are not elapsed timeouts.
                                    result=item with{Evidence=error is RequestStageTimeoutException timeout?new VerificationEvidence(null,"STAGE_TIMEOUT","未执行","请求阶段超时",timeout.Message,verifier is MockAccountVerifier):null,Status=timedOut?10:11,Reason=(byte)(timedOut?(stage=="TCPConnect"?14:stage=="SOCKS5Handshake"?15:stage=="AccountVerification"?16:2):stage=="AcquireProxy"?9:error is InvalidDataException?10:error is SocketException?11:12)};break;
                                }
                                finally{proxy?.Dispose();lease?.Dispose();}
                            }
                        }
                        finally{Interlocked.Decrement(ref inFlight);}
                    }
                    await output.Writer.WriteAsync(result,token);
                }
            }
            catch(Exception error){if(error is RequestStageTimeoutException timeout)Interlocked.CompareExchange(ref registrationTimeout,timeout,null);failure.Cancel();throw;}
            finally{await ReleaseDevice();}
        }
        async Task WriteResults()
        {
            try
            {
                var waiting = new Dictionary<long, MockLine>(); var record = new byte[32]; var index = new byte[8];var deviceBytes=new byte[12];
                await foreach (var result in output.Reader.ReadAllAsync())
                {
                    await WaitForResumeAsync(job,token);
                    waiting.Add(result.Row, result); reorderPeak = Math.Max(reorderPeak, waiting.Count);
                    while (waiting.Remove(rows + 1, out var item))
                    {
                        BinaryPrimitives.WriteInt64LittleEndian(record, item.Offset); BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(8), item.Length); BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(16), item.Span); record[24] = (byte)item.Status; record[25] = item.Reason;
                        evidenceStore?.Append(item.Evidence);
                        record[26]=options.UseProxyFlow?(byte)2:(byte)0;record[27]=0;BinaryPrimitives.WriteInt32LittleEndian(record.AsSpan(28),item.ProxyIndex);
                        if(deviceIndex is not null){BinaryPrimitives.WriteInt32LittleEndian(deviceBytes,item.DeviceIndex);BinaryPrimitives.WriteInt32LittleEndian(deviceBytes.AsSpan(4),item.DeviceUsed);BinaryPrimitives.WriteInt32LittleEndian(deviceBytes.AsSpan(8),item.DeviceLimit);deviceIndex.Write(deviceBytes);}
                        records!.Write(record); BinaryPrimitives.WriteInt64LittleEndian(index, rows); categoryStreams[item.Status].Write(index);
                        rows++; counts[item.Status]++; committed = item.Offset + item.Span; window.Release();
                    }
                    if (clock.ElapsedMilliseconds - lastCommit >= 500) Commit("Running");
                }
            }
            catch { failure.Cancel(); throw; }
        }
        try
        {
            if(options.SkipAfterAccountSuccess)
            {
                var successPath=Path.Combine(job.Folder,"account-success.sqlite");var missing=!File.Exists(successPath);accountSuccess=new(successPath,committedRows:resume?baseRows:null);
                if(resume)await RestoreSuccessTailAsync(job,accountSuccess,missing?1:Math.Max(1,job.View.AccountSuccessRebuildFromRow),baseRows,token);
            }
            records = new FileStream(Path.Combine(job.Folder, "rows.bin"), resume?FileMode.OpenOrCreate:FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1024 * 1024);
            if(job.View.VerificationEvidenceVersion>0)evidenceStore=new(job.Folder,resume);
            if(options.UseDevicePool)deviceIndex=new FileStream(Path.Combine(job.Folder,"devices.idx"),resume?FileMode.OpenOrCreate:FileMode.CreateNew,FileAccess.Write,FileShare.Read,65536);
            foreach (var category in Categories) categoryStreams.Add(new FileStream(Path.Combine(job.Folder, category + ".idx"), resume?FileMode.OpenOrCreate:FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536));
            if(resume){records.Position=records.Length;if(deviceIndex is not null)deviceIndex.Position=deviceIndex.Length;foreach(var stream in categoryStreams)stream.Position=stream.Length;}
            var workers = Enumerable.Range(0, options.Concurrency).Select(slot => Worker(slot)).ToArray(); var producer = Task.Run(Produce); var writer = WriteResults();
            var finishWorkers = Task.Run(async () => { try { await Task.WhenAll(workers); } finally { output.Writer.TryComplete(); } });
            await Task.WhenAll(producer, finishWorkers, writer);
            token.ThrowIfCancellationRequested(); if (committed != job.View.TotalBytes) throw new InvalidDataException("Uncommitted result gap.");
            await DrainSidecars();evidenceStore?.Flush(true);deviceIndex?.Flush(true);records.Flush(true); foreach (var stream in categoryStreams) stream.Flush(true); Commit("Completed");
        }
        catch (Exception error)
        {
            try { await DrainSidecars();Commit(job.Cancellation.IsCancellationRequested ? "Cancelled" : "Failed", job.Cancellation.IsCancellationRequested ? "本地模拟已取消；仅连续已提交前缀可导出。" : registrationTimeout?.Message??("本地模拟未完成：" + error.GetType().Name)); }
            catch { lock (sync) job.View = job.View with { State = "Failed", Error = "结果或检查点写入失败；请检查磁盘。" }; }
        }
        finally { refillStop.Cancel();trace?.Writer.TryComplete();try{await refiller;await traceWriter;}catch{}rateStop.Cancel();await speedPublisher;if(accountSuccess is not null){try{await accountSuccess.DisposeAsync();}catch{}}evidenceStore?.Dispose();deviceIndex?.Dispose();records?.Dispose(); foreach (var stream in categoryStreams) stream.Dispose(); if (!gateReleased) scanGate.Release(); }
    }
}
