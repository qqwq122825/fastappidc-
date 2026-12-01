using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using Node.Contracts;
using Node.Engine;

namespace Node.Host;

internal static class DataFileEndpoints
{
    public static void Map(WebApplication app, DataFileWorkspace lab, Func<HttpContext, string, FileSimulationRequest, bool, Task<DataFileView>> startProxyFlow)
    {
        var tickets = new Dictionary<string, (string Owner, string Id, string Category, DateTime Expires)>();
        var ticketSync = new object();
        // Serialize file requests with cleanup, including chunks/downloads and
        // the provider-extraction window before the simulation becomes busy.
        var fileRequestGate=new SemaphoreSlim(1,1);
        app.Use(async (c,next)=>
        {
            if(!c.Request.Path.StartsWithSegments("/files")&&!c.Request.Path.StartsWithSegments("/file-exports")&&!c.Request.Path.StartsWithSegments("/file-download")&&!c.Request.Path.StartsWithSegments("/file-export-download")){await next(c);return;}
            await fileRequestGate.WaitAsync(c.RequestAborted);try{await next(c);}finally{fileRequestGate.Release();}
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
                if (request.DeviceCooldownSeconds is <0 or >3600 || request.DeviceMaxUses<1 || request.ProxyTtlSeconds is <1 or >3600 || request.Concurrency is < 1 or > 8192 || request.MinDelayMs < 1 || request.MaxDelayMs < request.MinDelayMs || request.MaxDelayMs > 60000 || request.ProxyTimeoutSeconds is < 1 or > 60 || request.DelayMs is < 0 or > 60000 || request.SuccessPercent is < 0 or > 100 || request.ProxyRetryCount is < 0 or > 5) return Results.BadRequest();
                var started = await startProxyFlow(c, id, request,false);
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
        app.MapPost("/files/{id}/resume",async(string id,HttpContext c)=>
        {
            try
            {
                var owner=Owner(c);if(lab.Get(owner,id).State=="Running")return Safe(()=>Results.Json(lab.Pause(owner,id,false)));
                if(lab.IsBusy)return Results.Conflict();var options=lab.ResumeOptions(owner,id);
                if(!options.UseProxyFlow)return Results.Json(await lab.ResumeSimulationAsync(owner,id));
                if(!await mockStartGate.WaitAsync(0))return Results.Conflict();
                try{return Results.Json(await startProxyFlow(c,id,options,true));}finally{mockStartGate.Release();}
            }
            catch(Exception error)when(error is InvalidOperationException or IOException or ArgumentException){return Results.Conflict(new{error=error.Message});}
        });
        app.MapPost("/files/history/{id}/delete",(string id,ClearDataRequest request,HttpContext c)=>request.Confirm?Safe(()=>Results.Json(lab.DeleteHistory(Owner(c),id))):Results.BadRequest(new{error="需要确认删除任务结果；原始TXT保留。"}));
        app.MapGet("/files/{id}/rows", (string id, HttpContext c) => Safe(() =>
        {
            var page = long.TryParse(c.Request.Query["page"], out var p) ? p : 1;
            var size = int.TryParse(c.Request.Query["size"], out var s) ? s : 100;
            var category = c.Request.Query["category"].FirstOrDefault() ?? "all";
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
        var exportTickets = new Dictionary<string, (string Owner, string Id, DateTime Expires)>();
        app.MapPost("/files/clear",(ClearDataRequest request,HttpContext c)=>
        {
            if(!(bool)c.Items["admin"]!)return Results.StatusCode(403);
            if(!request.Confirm)return Results.BadRequest(new{error="需要确认清理；请先停止任务和导出。"});
            return Safe(()=>{var result=lab.ClearData();lock(ticketSync){tickets.Clear();exportTickets.Clear();}return Results.Json(result);});
        });
        app.MapPost("/files/{id}/exports", (string id, HttpContext c) => Safe(() => Results.Json(lab.StartExport(Owner(c), id, c.Request.Query["category"].FirstOrDefault() ?? "all",c.Request.Query["format"].FirstOrDefault()??"original"))));
        app.MapGet("/file-exports/{id}", (string id, HttpContext c) => Safe(() => Results.Json(lab.GetExport(Owner(c), id))));
        app.MapPost("/file-exports/{id}/cancel", (string id, HttpContext c) => Safe(() => Results.Json(lab.CancelExport(Owner(c), id))));
        app.MapPost("/file-exports/{id}/download-ticket", (string id, HttpContext c) => Safe(() =>
        {
            lab.ExportDownloadPath(Owner(c), id); var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            lock (ticketSync)
            {
                foreach (var old in exportTickets.Where(p => p.Value.Expires < DateTime.UtcNow).Select(p => p.Key).ToList()) exportTickets.Remove(old);
                if (exportTickets.Count >= 128) throw new InvalidOperationException();
                exportTickets[token] = (Owner(c), id, DateTime.UtcNow.AddMinutes(2));
            }
            return Results.Json(new { url = "/file-export-download/" + token, expiresSeconds = 120 });
        }));
        app.MapGet("/file-export-download/{token}", async (string token, HttpContext c) =>
        {
            (string Owner, string Id, DateTime Expires) ticket;
            lock (ticketSync) { if (!exportTickets.Remove(token, out ticket) || ticket.Expires < DateTime.UtcNow) { c.Response.StatusCode = 401; return; } }
            try
            {
                var view = lab.GetExport(ticket.Owner, ticket.Id);
                await Results.File(lab.ExportDownloadPath(ticket.Owner, ticket.Id), "text/plain", view.Name, enableRangeProcessing: true).ExecuteAsync(c);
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
