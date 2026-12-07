using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using Node.Contracts;
using Node.Engine;

namespace Node.Host;

internal static class DataFileEndpoints
{
    private sealed class StatusPollObservation
    {
        private int active;private long oldest,completed,lastTicks,lastCompleted,webObserved;private double webMs=-1,webAge=-1;
        internal void Begin(HttpContext c)
        {
            if(Interlocked.Increment(ref active)==1)Interlocked.Exchange(ref oldest,System.Diagnostics.Stopwatch.GetTimestamp());
            if(c.Request.Headers["X-Node-Client"]=="web")
            {
                static double Number(string? value)=>double.TryParse(value,System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out var n)&&double.IsFinite(n)&&n>=0?Math.Min(n,86400000):-1;
                Volatile.Write(ref webMs,Number(c.Request.Headers["X-Node-UI-Poll-Ms"]));Volatile.Write(ref webAge,Number(c.Request.Headers["X-Node-UI-Render-Age-Ms"]));Interlocked.Exchange(ref webObserved,System.Diagnostics.Stopwatch.GetTimestamp());
            }
        }
        internal void End(long started){Interlocked.Exchange(ref lastTicks,System.Diagnostics.Stopwatch.GetTimestamp()-started);Interlocked.Exchange(ref lastCompleted,System.Diagnostics.Stopwatch.GetTimestamp());Interlocked.Increment(ref completed);Interlocked.Decrement(ref active);}
        internal StatusPollSample Capture()
        {
            var count=Volatile.Read(ref active);var done=Interlocked.Read(ref lastCompleted);var web=Interlocked.Read(ref webObserved);var ms=Volatile.Read(ref webMs);var age=Volatile.Read(ref webAge);
            return new(){Completed=Interlocked.Read(ref completed),Active=count,OldestActiveMs=count==0?0:System.Diagnostics.Stopwatch.GetElapsedTime(Interlocked.Read(ref oldest)).TotalMilliseconds,LastServerMs=Interlocked.Read(ref lastTicks)*1000d/System.Diagnostics.Stopwatch.Frequency,LastCompletedAgeMs=done==0?null:System.Diagnostics.Stopwatch.GetElapsedTime(done).TotalMilliseconds,PreviousWebRoundTripMs=ms<0?null:ms,PreviousWebRenderAgeMs=age<0?null:age,WebObservationAgeMs=web==0?null:System.Diagnostics.Stopwatch.GetElapsedTime(web).TotalMilliseconds};
        }
    }
    private sealed class LocalOpenJob(string owner,LocalFileOpenView view)
    {
        private readonly object sync=new();
        internal string Owner { get; }=owner;
        internal DateTime CreatedUtc { get; }=DateTime.UtcNow;
        internal CancellationTokenSource Cancellation { get; }=new();
        private LocalFileOpenView view=view;
        internal LocalFileOpenView Snapshot(){lock(sync)return view;}
        internal void Update(Func<LocalFileOpenView,LocalFileOpenView> change){lock(sync)view=change(view);}
    }
    public static void Map(WebApplication app, DataFileWorkspace lab, Func<HttpContext, string, FileSimulationRequest, Task<DataFileView>> startProxyFlow)
    {
        StallProbeTimeline.Attach(app);
        var tickets = new Dictionary<string, (string Owner, string Id, string Category, DateTime Expires)>();
        var ticketSync = new object();
        var exportTickets = new Dictionary<string, (string Owner, string Id, string FileId, DateTime Expires)>();
        var localOpens=new ConcurrentDictionary<string,LocalOpenJob>();var localOpenGate=new SemaphoreSlim(1,1);
        // Keep preparation/upload mutations serialized, but never hold the control
        // gate while streaming. Cleanup fails fast while a download owns its files.
        var fileRequestGate=new SemaphoreSlim(1,1);var activeDownloads=0;
        var fileGateWaiting=0;var fileGateActive=0;long fileGateHeldSince=0;
        var lifecycleSync=new object();var activeRequests=0;var maintenance=false;
        var pendingStarts=new ConcurrentDictionary<string,CancellationTokenSource>();
        var statusPolls=new ConcurrentDictionary<string,StatusPollObservation>();
        app.Use(async(c,next)=>
        {
            if(!HttpMethods.IsGet(c.Request.Method)||c.Request.Path!="/files/current"){await next(c);return;}
            var observation=statusPolls.GetOrAdd((string)c.Items["owner"]!,_=>new());var started=System.Diagnostics.Stopwatch.GetTimestamp();
            observation.Begin(c);
            try{await next(c);}finally{observation.End(started);}
        });
        void GateReleased(){Volatile.Write(ref fileGateActive,0);Interlocked.Exchange(ref fileGateHeldSince,0);fileRequestGate.Release();}
        app.Use(async(c,next)=>
        {
            var download=c.Request.Path.StartsWithSegments("/file-download")||c.Request.Path.StartsWithSegments("/file-export-download");
            if(!c.Request.Path.StartsWithSegments("/files")&&!c.Request.Path.StartsWithSegments("/file-exports")&&!download){await next(c);return;}
            var path=c.Request.Path.Value?.TrimEnd('/')??"";
            var destructive=path.Equals("/files/clear",StringComparison.OrdinalIgnoreCase)||path.EndsWith("/delete",StringComparison.OrdinalIgnoreCase);
            var admitted=false;
            lock(lifecycleSync)
            {
                if(!maintenance&&(!destructive||activeRequests==0))
                {if(destructive)maintenance=true;else activeRequests++;admitted=true;}
            }
            if(!admitted){c.Response.StatusCode=409;await c.Response.WriteAsJsonAsync(new{error="文件操作或维护仍在进行，请稍后重试；未清理或删除数据。"});return;}
            try
            {
                if(destructive&&localOpens.Values.Any(open=>open.Snapshot().State is not ("Completed" or "Failed" or "Cancelled")))
                {c.Response.StatusCode=409;await c.Response.WriteAsJsonAsync(new{error="文件仍在识别/转码，未清理数据。"});return;}
                var control=path.EndsWith("/pause",StringComparison.OrdinalIgnoreCase)||path.EndsWith("/resume",StringComparison.OrdinalIgnoreCase)||path.EndsWith("/cancel",StringComparison.OrdinalIgnoreCase);
                // Reads/control never sit behind an unrelated upload, export or provider request.
                // Lifecycle admission still excludes destructive maintenance from ALL live requests.
                if(HttpMethods.IsGet(c.Request.Method)||control||download)
                {
                    if(download)Interlocked.Increment(ref activeDownloads);
                    try{await next(c);}finally{if(download)Interlocked.Decrement(ref activeDownloads);}
                    return;
                }
                Interlocked.Increment(ref fileGateWaiting);
                try{await fileRequestGate.WaitAsync(c.RequestAborted);}finally{Interlocked.Decrement(ref fileGateWaiting);}
                Interlocked.Exchange(ref fileGateHeldSince,System.Diagnostics.Stopwatch.GetTimestamp());Volatile.Write(ref fileGateActive,1);
                try{await next(c);}finally{GateReleased();}
            }
            finally{lock(lifecycleSync){if(destructive)maintenance=false;else activeRequests--;}}
        });
        // Intentionally outside /files and /file-exports: diagnostics must not queue
        // behind the very file operation the operator is trying to diagnose.
        app.MapGet("/diagnostics/stall",(HttpContext c)=>
        {
            if(c.Items["admin"] is not true)return Results.StatusCode(403);
            var probeId=c.Items["StallProbeId"] as string??Guid.NewGuid().ToString("N");
            StallProbeTimeline.Receive(probeId,"HandlerFallback");
            StallProbeTimeline.BeginHandler(probeId);
            var handlerStarted=System.Diagnostics.Stopwatch.GetTimestamp();
            using var process=System.Diagnostics.Process.GetCurrentProcess();process.Refresh();
            var workingSet=process.WorkingSet64;var cpu=process.TotalProcessorTime.TotalMilliseconds;var threads=process.Threads.Count;
            var processMs=System.Diagnostics.Stopwatch.GetElapsedTime(handlerStarted).TotalMilliseconds;
            var workStarted=System.Diagnostics.Stopwatch.GetTimestamp();var work=lab.CaptureStallSnapshot(Owner(c),c.Request.Query["id"].ToString());
            var workMs=System.Diagnostics.Stopwatch.GetElapsedTime(workStarted).TotalMilliseconds;
            var held=Interlocked.Read(ref fileGateHeldSince);
            return Results.Json(new StallBackendSnapshot
            {
                ProbeTiming=StallProbeTimeline.Ready(probeId),
                BuildVersion=typeof(DataFileEndpoints).Assembly.GetName().Version?.ToString()??"",
                ProcessProbeMs=processMs,WorkProbeMs=workMs,HandlerMs=System.Diagnostics.Stopwatch.GetElapsedTime(handlerStarted).TotalMilliseconds,
                StatusPoll=statusPolls.TryGetValue(Owner(c),out var status)?status.Capture():null,
                Pid=Environment.ProcessId,WorkingSetBytes=workingSet,
                CpuTotalMs=cpu,ProcessThreads=threads,
                ThreadPoolThreads=ThreadPool.ThreadCount,ThreadPoolPending=ThreadPool.PendingWorkItemCount,
                ManagedBytes=GC.GetTotalMemory(false),Gen2Collections=GC.CollectionCount(2),
                FileGateWaiting=Volatile.Read(ref fileGateWaiting),FileGateActive=Volatile.Read(ref fileGateActive)!=0,
                FileGateHeldMs=held==0?0:System.Diagnostics.Stopwatch.GetElapsedTime(held).TotalMilliseconds,
                Work=work
            });
        });
        static string Owner(HttpContext c) => (string)c.Items["owner"]!;
        static IResult Safe(Func<IResult> action)
        {
            try { return action(); }
            catch (FileNotFoundException) { return Results.NotFound(); }
            catch (DirectoryNotFoundException) { return Results.NotFound(); }
            catch (FormatException error) { return Results.BadRequest(new { error = error.Message }); }
            catch (ArgumentException) { return Results.BadRequest(new { error = "参数无效；仅支持TXT，分页最多500行，单文件最多16GiB。" }); }
            catch (OverflowException) { return Results.BadRequest(); }
            catch (InvalidDataException) { return Results.Conflict(new { error = "源文件或缓存发生变化，需重新登记。" }); }
            catch (InvalidOperationException) { return Results.Conflict(new { error = "已有文件在解析、上传偏移不匹配或源尚未就绪。" }); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Results.Json(new { error = "文件操作失败，请检查磁盘空间、文件存在性及权限。" }, statusCode: 503); }
        }
        app.MapPost("/files/local", (LocalDataFileRequest request, HttpContext c) =>
            (bool)c.Items["admin"]! ? Safe(() => Results.Json(lab.StartLocal(Owner(c), request.Path, request.PrepareOnly))) : Results.StatusCode(403));
        IResult BeginLocalOpen(LocalDataFileRequest request,HttpContext c)
        {
            if(!(bool)c.Items["admin"]!)return Results.StatusCode(403);
            try
            {
                var path=Path.GetFullPath(request.Path);var info=new FileInfo(path);
                if(!info.Exists||!path.EndsWith(".txt",StringComparison.OrdinalIgnoreCase)||info.Length<=0||info.Length>DataFileWorkspace.MaximumFileBytes)return Results.BadRequest(new{error="请选择1个可读且不超过16GiB的TXT文件。"});
                foreach(var old in localOpens.Where(item=>item.Value.CreatedUtc<DateTime.UtcNow.AddHours(-1)).Select(item=>item.Key).ToArray())localOpens.TryRemove(old,out _);
                if(!localOpenGate.Wait(0))return Results.Conflict(new{error="已有文件正在识别或转码，请等待完成。"});
                var ticket=Guid.NewGuid().ToString("N");var job=new LocalOpenJob(Owner(c),new(){Ticket=ticket,State="Detecting",Name=info.Name,TotalBytes=info.Length,Message="正在识别前1MiB编码…"});localOpens[ticket]=job;
                _=Task.Run(()=>
                {
                    try
                    {
                        var result=lab.StartLocal(job.Owner,path,request.PrepareOnly,(processed,total,encoding,converting)=>job.Update(view=>view with{State=converting?"Converting":"Detecting",BytesProcessed=processed,TotalBytes=total,Encoding=encoding,Converting=converting,Message=converting?$"检测到{encoding}，正在转为UTF-8…":$"已识别{encoding}，无需转码。"}),job.Cancellation.Token);
                        job.Update(view=>view with{State="Completed",BytesProcessed=view.TotalBytes,Encoding=result.HeaderEncoding,Converting=result.Source=="LocalConverted",Message=result.Source=="LocalConverted"?"转码完成，UTF-8文件已就绪。":"标准UTF-8文件已就绪。",Result=result});
                    }
                    catch(OperationCanceledException){job.Update(view=>view with{State="Cancelled",Message="文件打开已取消。"});}
                    catch(FormatException error){job.Update(view=>view with{State="Failed",Message=error.Message});}
                    catch(Exception error)when(error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException){job.Update(view=>view with{State="Failed",Message="文件处理失败："+error.Message});}
                    catch(Exception error){RunLog.Error("file","background-open-failed",error);job.Update(view=>view with{State="Failed",Message="文件处理发生内部错误，请查看 data\\run.log。"});}
                    finally{localOpenGate.Release();}
                });
                return Results.Json(job.Snapshot(),statusCode:202);
            }
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){return Results.BadRequest(new{error="无法打开TXT："+error.Message});}
        }
        app.MapPost("/local-file-open",BeginLocalOpen);
        app.MapGet("/local-file-open/{ticket}",(string ticket,HttpContext c)=>localOpens.TryGetValue(ticket,out var job)&&job.Owner==Owner(c)?Results.Json(job.Snapshot()):Results.NotFound());
        app.MapDelete("/local-file-open/{ticket}",(string ticket,HttpContext c)=>
        {
            if(!localOpens.TryGetValue(ticket,out var job)||job.Owner!=Owner(c))return Results.NotFound();
            job.Cancellation.Cancel();return Results.Json(job.Snapshot());
        });
        app.MapPost("/files/uploads", (UploadFileRequest request, HttpContext c) => Safe(() => Results.Json(lab.CreateUpload(Owner(c), request))));
        app.MapGet("/files/uploads/{id}", (string id, HttpContext c) => Safe(() => Results.Json(lab.Upload(Owner(c), id))));
        app.MapPut("/files/uploads/{id}", async (string id, HttpContext c) =>
        {
            if (!long.TryParse(c.Request.Query["offset"], out var offset) || offset < 0) return Results.BadRequest();
            if (c.Request.ContentLength > DataFileWorkspace.ChunkBytes) return Results.StatusCode(413);
            var size = c.Features.Get<IHttpMaxRequestBodySizeFeature>(); if (size is { IsReadOnly: false }) size.MaxRequestBodySize = DataFileWorkspace.ChunkBytes;
            try { return Results.Json(await lab.AppendChunkAsync(Owner(c), id, offset, c.Request.Body, c.RequestAborted)); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (ArgumentException) { return Results.BadRequest(); }
            catch (InvalidOperationException) { return Results.Conflict(new { error = "偏移冲突，请查询已收到的字节数再恢复。" }); }
            catch (FileNotFoundException) { return Results.NotFound(); }
            catch (DirectoryNotFoundException) { return Results.NotFound(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Results.Json(new { error = "缓存写入失败或磁盘低水位，未提交此块。" }, statusCode: 503); }
        });
        app.MapPost("/files/uploads/{id}/complete", (string id, HttpContext c) => Safe(() => Results.Json(lab.FinishUpload(Owner(c), id, c.Request.Query["prepareOnly"] == "true"))));
        var mockStartGate = new SemaphoreSlim(1, 1);
        app.MapPost("/files/{id}/simulate", async (string id, FileSimulationRequest request, HttpContext c) =>
        {
            if (!request.UseProxyFlow) return Safe(() => Results.Json(lab.StartSimulation(Owner(c), id, request)));
            if (!await mockStartGate.WaitAsync(0)) return Results.Conflict();
            try
            {
                if (lab.IsBusy) return Results.Conflict();
                // Check file ownership and cheap parameters before any provider call.
                if(lab.Get(Owner(c), id).ValidationStarted)return Results.Conflict(new{error="历史/已启动任务不支持重新校验，请重新选择TXT。"});
                if (request.StartRow<0 || request.DeviceCooldownSeconds is <0 or >3600 || request.DeviceMaxUses<1 || request.PublicHeaderReuse<1 || request.ProxyTtlSeconds is <1 or >3600 || request.Concurrency is < 1 or > 8192 || request.MinDelayMs < 1 || request.MaxDelayMs < request.MinDelayMs || request.MaxDelayMs > 60000 || request.ProxyTimeoutSeconds is < 1 or > 60 || request.DelayMs is < 0 or > 60000 || request.SuccessPercent is < 0 or > 100 || request.ProxyRetryCount is < 0 or > 5 || request.DeferredTimeoutLimit is <0 or >20) return Results.BadRequest();
                using var startStop=CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted,app.Lifetime.ApplicationStopping);
                var key=Owner(c)+":"+id;pendingStarts[key]=startStop;c.Items["file-start-token"]=startStop.Token;
                try
                {
                    var started=await startProxyFlow(c,id,request);
                    if(startStop.IsCancellationRequested){lab.Cancel(Owner(c),started.Id);throw new OperationCanceledException();}
                    return Results.Json(started);
                }
                finally{pendingStarts.TryRemove(key,out _);}
            }
            catch (ArgumentException) { return Results.BadRequest(new { error = "请先保存有效代理API与参数；文件不自动提取。" }); }
            catch (Exception e) when (e is InvalidOperationException or IOException or OperationCanceledException) { return Results.Conflict(new { error = "代理提取未完成：" + e.Message }); }
            finally { mockStartGate.Release(); }
        });
        app.MapGet("/files/current", (HttpContext c) => Safe(() => lab.Current(Owner(c)) is { } current ? Results.Json(current) : Results.NoContent()));
        app.MapGet("/files/history", (HttpContext c) => Safe(()=>Results.Json(lab.History(Owner(c),int.TryParse(c.Request.Query["offset"],out var offset)?offset:0,int.TryParse(c.Request.Query["limit"],out var limit)?limit:50,c.Request.Query["resultsOnly"]=="true"))));
        app.MapPost("/files/history/{id}/select", (string id,HttpContext c) => Safe(()=>Results.Json(lab.SelectHistory(Owner(c),id))));
        app.MapGet("/files/{id}/debug-attempts",(string id,HttpContext c)=>Safe(()=>Results.Json(lab.DebugTrace(Owner(c),id,int.TryParse(c.Request.Query["offset"],out var offset)?offset:0,int.TryParse(c.Request.Query["limit"],out var limit)?limit:100))));
        app.MapGet("/files/{id}", (string id, HttpContext c) => Safe(() => Results.Json(lab.Get(Owner(c), id))));
        app.MapPost("/files/{id}/cancel",(string id,HttpContext c)=>
        {
            if(pendingStarts.TryGetValue(Owner(c)+":"+id,out var startStop))try{startStop.Cancel();}catch(ObjectDisposedException){}
            return Safe(()=>Results.Json(lab.Cancel(Owner(c),id)));
        });
        app.MapPost("/files/{id}/pause",(string id,HttpContext c)=>Safe(()=>Results.Json(lab.Pause(Owner(c),id,true))));
        app.MapPost("/files/{id}/resume",(string id,HttpContext c)=>
        {
            var owner=Owner(c);var view=lab.Get(owner,id);
            return view.State=="Running"?Safe(()=>Results.Json(lab.Pause(owner,id,false))):Results.Conflict(new{error="历史任务只读；请重新选择TXT并填写开始行号。"});
        });
        app.MapPost("/files/history/{id}/delete",(string id,ClearDataRequest request,HttpContext c)=>request.Confirm?Safe(()=>
        {
            var owner=Owner(c);var result=lab.DeleteHistory(owner,id);
            lock(ticketSync)
            {
                foreach(var key in tickets.Where(item=>item.Value.Owner==owner&&item.Value.Id==id).Select(item=>item.Key).ToArray())tickets.Remove(key);
                foreach(var key in exportTickets.Where(item=>item.Value.Owner==owner&&item.Value.FileId==id).Select(item=>item.Key).ToArray())exportTickets.Remove(key);
            }
            return Results.Json(result);
        }):Results.BadRequest(new{error="需要确认删除任务结果；原始TXT保留。"}));
        app.MapGet("/files/{id}/rows", (string id, HttpContext c) => Safe(() =>
        {
            var page = long.TryParse(c.Request.Query["page"], out var p) ? p : 1;
            var size = int.TryParse(c.Request.Query["size"], out var s) ? s : 100;
            var category = c.Request.Query["category"].FirstOrDefault() ?? "all";
            if(c.Request.Query["preview"].FirstOrDefault() is "true" or "1")return Results.Json(lab.Preview(Owner(c),id,category,c.Request.Query["query"].FirstOrDefault()??""));
            return Results.Json(lab.Page(Owner(c), id, category, page, size));
        }));
        app.MapPost("/files/{id}/export-ticket", (string id, HttpContext c) => Safe(() =>
        {
            var view = lab.Get(Owner(c), id); if (view.State == "Running") throw new InvalidOperationException();
            var category = c.Request.Query["category"].FirstOrDefault() ?? "all";
            if (category != "all" && !DataFileWorkspace.Categories.Contains(category)) throw new ArgumentException();
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            lock (ticketSync)
            {
                foreach (var key in tickets.Where(p => p.Value.Expires < DateTime.UtcNow).Select(p => p.Key).ToList()) tickets.Remove(key);
                if (tickets.Count >= 128) throw new InvalidOperationException();
                tickets[token] = (Owner(c), id, category, DateTime.UtcNow.AddMinutes(2));
            }
            return Results.Json(new { url = "/file-download/" + token, expiresSeconds = 120 });
        }));
        app.MapPost("/files/clear",(ClearDataRequest request,HttpContext c)=>
        {
            if(!(bool)c.Items["admin"]!)return Results.StatusCode(403);
            if(!request.Confirm)return Results.BadRequest(new{error="需要确认清理；请先停止任务和导出。"});
            return Safe(()=>{var result=lab.ClearData();lock(ticketSync){tickets.Clear();exportTickets.Clear();}return Results.Json(result);});
        });
        app.MapPost("/files/{id}/exports", (string id, HttpContext c) => Safe(() => Results.Json(lab.StartExport(Owner(c), id, c.Request.Query["category"].FirstOrDefault() ?? "all",c.Request.Query["format"].FirstOrDefault()??"original"))));
        app.MapPost("/files/{id}/repeat", (string id, HttpContext c) => Safe(() => Results.Json(lab.PrepareAgain(Owner(c),id))));
        app.MapGet("/file-exports/{id}", (string id, HttpContext c) => Safe(() => Results.Json(lab.GetExport(Owner(c), id))));
        app.MapPost("/file-exports/{id}/cancel", (string id, HttpContext c) => Safe(() => Results.Json(lab.CancelExport(Owner(c), id))));
        app.MapPost("/file-exports/{id}/download-ticket", (string id, HttpContext c) => Safe(() =>
        {
            lab.ExportDownloadPath(Owner(c), id); var view=lab.GetExport(Owner(c),id);var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            lock (ticketSync)
            {
                foreach (var old in exportTickets.Where(p => p.Value.Expires < DateTime.UtcNow).Select(p => p.Key).ToList()) exportTickets.Remove(old);
                if (exportTickets.Count >= 128) throw new InvalidOperationException();
                exportTickets[token] = (Owner(c), id, view.FileId, DateTime.UtcNow.AddMinutes(2));
            }
            return Results.Json(new { url = "/file-export-download/" + token, expiresSeconds = 120 });
        }));
        app.MapGet("/file-export-download/{token}", async (string token, HttpContext c) =>
        {
            (string Owner, string Id, string FileId, DateTime Expires) ticket;
            lock (ticketSync) { if (!exportTickets.Remove(token, out ticket) || ticket.Expires < DateTime.UtcNow) { c.Response.StatusCode = 401; return; } }
            try
            {
                var view = lab.GetExport(ticket.Owner, ticket.Id);
                var contentType=view.Name.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)?"application/zip":"text/plain; charset=utf-8";
                await Results.File(lab.ExportDownloadPath(ticket.Owner, ticket.Id), contentType, view.Name, enableRangeProcessing: true).ExecuteAsync(c);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException) { c.Response.StatusCode = 409; }
        });
        app.MapGet("/file-download/{token}", async (string token, HttpContext c) =>
        {
            (string Owner, string Id, string Category, DateTime Expires) ticket;
            lock (ticketSync) { if (!tickets.Remove(token, out ticket) || ticket.Expires < DateTime.UtcNow) { c.Response.StatusCode = 401; return; } }
            var view = lab.Get(ticket.Owner, ticket.Id);
            c.Response.ContentType = "text/plain; charset=utf-8";
            c.Response.Headers.ContentDisposition = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(ticket.Category + "-" + view.Name);
            try { await lab.ExportAsync(ticket.Owner, ticket.Id, ticket.Category, c.Response.Body, c.RequestAborted); }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException) { if (!c.Response.HasStarted) c.Response.StatusCode = 409; else c.Abort(); }
        });
    }
}

// Diagnostic endpoint only. Bounded in-memory timeline; never writes on a business request.
// Sideband snapshots recover server timing even when the client abandoned a probe.
internal static class StallProbeTimeline
{
    private sealed record Slot(DiagnosticProbeTiming Value,long Received,long? Handler=null);
    private static readonly ConcurrentDictionary<string,Slot> Entries=new();
    private static readonly ConcurrentQueue<string> Order=new();
    internal static void Attach(WebApplication app,string receivePoint="FileEndpointMiddleware")
    {
        var properties=((Microsoft.AspNetCore.Builder.IApplicationBuilder)app).Properties;
        if(properties.ContainsKey("StallProbeTimelineAttached"))return;
        properties["StallProbeTimelineAttached"]=true;
        app.Use(async(context,next)=>
        {
            // Only an explicitly numbered diagnostic request is recorded here.
            if(context.Request.Path=="/diagnostics/stall"&&Guid.TryParseExact(context.Request.Headers["X-Stall-Probe"],"N",out var guid))
            {
                var id=guid.ToString("N");context.Items["StallProbeId"]=id;Receive(id,receivePoint);
                context.Response.OnStarting(()=>{Starting(id,context.Response.StatusCode);return Task.CompletedTask;});
                context.Response.OnCompleted(()=>{Complete(id);return Task.CompletedTask;});
            }
            await next(context);
        });
    }
    internal static void Receive(string id,string receivePoint="InjectedFixture")
    {
        if(!Guid.TryParseExact(id,"N",out _))return;
        var slot=new Slot(new(id,Environment.ProcessId,DateTimeOffset.UtcNow,ReceivePoint:receivePoint),System.Diagnostics.Stopwatch.GetTimestamp());
        if(Entries.TryAdd(id,slot))Order.Enqueue(id);
        while(Order.Count>64&&Order.TryDequeue(out var old))Entries.TryRemove(old,out _);
    }
    internal static void BeginHandler(string id)
    {
        if(Entries.TryGetValue(id,out var old))Entries.TryUpdate(id,old with{Handler=System.Diagnostics.Stopwatch.GetTimestamp(),Value=old.Value with{ServerHandlerStartedUtc=DateTimeOffset.UtcNow,ServerBeforeHandlerMs=System.Diagnostics.Stopwatch.GetElapsedTime(old.Received).TotalMilliseconds}},old);
    }
    internal static DiagnosticProbeTiming? Ready(string id)
    {
        if(!Entries.TryGetValue(id,out var old))return null;
        var updated=old with{Value=old.Value with{ServerReadyUtc=DateTimeOffset.UtcNow,ServerHandlingMs=old.Handler is {} began?System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds:null}};
        Entries.TryUpdate(id,updated,old);return updated.Value;
    }
    internal static void Starting(string id,int status)
    {
        if(Entries.TryGetValue(id,out var old))Entries.TryUpdate(id,old with{Value=old.Value with{ServerResponseStartingUtc=DateTimeOffset.UtcNow,ServerReceiveToResponseStartMs=System.Diagnostics.Stopwatch.GetElapsedTime(old.Received).TotalMilliseconds,ResponseStatus=status}},old);
    }
    internal static void Complete(string id)
    {
        if(Entries.TryGetValue(id,out var old))Entries.TryUpdate(id,old with{Value=old.Value with{ServerResponseCompletedUtc=DateTimeOffset.UtcNow,ServerReceiveToCompletedMs=System.Diagnostics.Stopwatch.GetElapsedTime(old.Received).TotalMilliseconds}},old);
    }
    internal static List<DiagnosticProbeTiming> Snapshot()
        =>Order.ToArray().Select(id=>Entries.TryGetValue(id,out var slot)?slot.Value:null).Where(value=>value is not null&&value.ServerReceivedUtc>DateTimeOffset.UtcNow.AddMinutes(-1)).Select(value=>value!).ToList();
}
