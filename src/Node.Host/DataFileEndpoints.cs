using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using Node.Contracts;
using Node.Engine;

namespace Node.Host;

internal static class DataFileEndpoints
{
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
        var tickets = new Dictionary<string, (string Owner, string Id, string Category, DateTime Expires)>();
        var ticketSync = new object();
        var exportTickets = new Dictionary<string, (string Owner, string Id, string FileId, DateTime Expires)>();
        var localOpens=new ConcurrentDictionary<string,LocalOpenJob>();var localOpenGate=new SemaphoreSlim(1,1);
        // Keep preparation/upload mutations serialized, but never hold the control
        // gate while streaming. Cleanup fails fast while a download owns its files.
        var fileRequestGate=new SemaphoreSlim(1,1);var activeDownloads=0;
        app.Use(async (c,next)=>
        {
            var download=c.Request.Path.StartsWithSegments("/file-download")||c.Request.Path.StartsWithSegments("/file-export-download");
            if(!c.Request.Path.StartsWithSegments("/files")&&!c.Request.Path.StartsWithSegments("/file-exports")&&!download){await next(c);return;}
            await fileRequestGate.WaitAsync(c.RequestAborted);
            if(download)
            {
                activeDownloads++;fileRequestGate.Release();
                try{await next(c);}
                finally{await fileRequestGate.WaitAsync();try{activeDownloads--;}finally{fileRequestGate.Release();}}
                return;
            }
            try
            {
                var path=c.Request.Path.Value?.TrimEnd('/')??"";
                if(activeDownloads>0&&(path.Equals("/files/clear",StringComparison.OrdinalIgnoreCase)||path.EndsWith("/delete",StringComparison.OrdinalIgnoreCase)))
                {c.Response.StatusCode=409;await c.Response.WriteAsJsonAsync(new{error="仍有下载进行中，请结束下载后再清理或删除。"});return;}
                await next(c);
            }
            finally{fileRequestGate.Release();}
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
                var started = await startProxyFlow(c, id, request);
                return Results.Json(started);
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
        app.MapPost("/files/{id}/cancel", (string id, HttpContext c) => Safe(() => Results.Json(lab.Cancel(Owner(c), id))));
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
