using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Node.Contracts.Ui;
using Node.Ui.Facade;

namespace OfflineTaskUiHost;

/// <summary>
/// 任务 JSON 接口：来源登记、启动、暂停、终止、快照、分页、计数、导出。
/// 所有者由宿主解析，浏览器不能指定所有者或服务器路径。
/// </summary>
internal static class TaskApi
{
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web);

    internal sealed record StartRequest(Guid SourceId, int Concurrency = 3000, int TimeoutSeconds = 15,
        int Retries = 3, int HeaderUses = 5, int DeviceUses = 29, int? MaxUnacknowledged = null);

    internal sealed record PauseRequest(Guid Id, bool Paused);

    internal static void Map(WebApplication app, TaskFacade facade, Func<HttpContext, Guid> resolveOwner,
        Func<Guid, Stream, CancellationToken, Task<Guid>> stageUpload)
    {
        var group = app.MapGroup("/api");

        group.MapPost("/source", async context =>
        {
            var owner = resolveOwner(context);
            var id = await stageUpload(owner, context.Request.Body, context.RequestAborted).ConfigureAwait(false);
            await Reply(context, HttpStatusCode.OK, new { sourceId = id }).ConfigureAwait(false);
        });

        group.MapPost("/start", async context =>
        {
            var owner = resolveOwner(context);
            var request = await ReadAsync<StartRequest>(context).ConfigureAwait(false);
            if (request is null) { await Reply(context, HttpStatusCode.BadRequest, new { error = "请求体为空。" }).ConfigureAwait(false); return; }
            try
            {
                var options = new SimulationOptions(request.Concurrency, request.TimeoutSeconds, request.Retries, 0, true,
                    request.HeaderUses, request.DeviceUses) { MaxUnacknowledged = request.MaxUnacknowledged };
                var handle = facade.StartSimulation(owner, request.SourceId, options);
                await Reply(context, HttpStatusCode.OK, new { id = handle.Id, snapshot = facade.Snapshot(owner, handle.Id) }).ConfigureAwait(false);
            }
            catch (Exception error) when (error is ArgumentOutOfRangeException or KeyNotFoundException)
            {
                await Reply(context, HttpStatusCode.BadRequest, new { error = error.Message }).ConfigureAwait(false);
            }
        });

        group.MapPost("/pause", async context =>
        {
            var owner = resolveOwner(context);
            var request = await ReadAsync<PauseRequest>(context).ConfigureAwait(false);
            if (request is null) { await Reply(context, HttpStatusCode.BadRequest, new { error = "请求体为空。" }).ConfigureAwait(false); return; }
            try { await Reply(context, HttpStatusCode.OK, facade.Pause(owner, request.Id, request.Paused)).ConfigureAwait(false); }
            catch (KeyNotFoundException) { await Reply(context, HttpStatusCode.NotFound, new { error = "任务不存在。" }).ConfigureAwait(false); }
        });

        group.MapPost("/cancel", async context =>
        {
            var owner = resolveOwner(context);
            var request = await ReadAsync<PauseRequest>(context).ConfigureAwait(false);
            if (request is null) { await Reply(context, HttpStatusCode.BadRequest, new { error = "请求体为空。" }).ConfigureAwait(false); return; }
            try { await Reply(context, HttpStatusCode.OK, facade.Cancel(owner, request.Id)).ConfigureAwait(false); }
            catch (KeyNotFoundException) { await Reply(context, HttpStatusCode.NotFound, new { error = "任务不存在。" }).ConfigureAwait(false); }
        });

        group.MapGet("/snapshot", async context =>
        {
            var owner = resolveOwner(context);
            if (!Guid.TryParse(context.Request.Query["id"], out var id))
            { await Reply(context, HttpStatusCode.BadRequest, new { error = "缺少任务 ID。" }).ConfigureAwait(false); return; }
            try
            {
                var snapshot = facade.Snapshot(owner, id);
                await Reply(context, HttpStatusCode.OK, new { snapshot }).ConfigureAwait(false);
            }
            catch (KeyNotFoundException) { await Reply(context, HttpStatusCode.NotFound, new { error = "任务不存在。" }).ConfigureAwait(false); }
        });

        group.MapGet("/page", async context =>
        {
            var owner = resolveOwner(context);
            if (!Guid.TryParse(context.Request.Query["id"], out var id))
            { await Reply(context, HttpStatusCode.BadRequest, new { error = "缺少任务 ID。" }).ConfigureAwait(false); return; }
            if (!int.TryParse(context.Request.Query["category"], out var category)) category = 0;
            if (!int.TryParse(context.Request.Query["page"], out var page)) page = 0;
            if (!int.TryParse(context.Request.Query["size"], out var size)) size = 100;
            try
            {
                var rows = await facade.PageAsync(owner, id, (ResultCategory)category, page, Math.Clamp(size, 1, 100), context.RequestAborted).ConfigureAwait(false);
                await Reply(context, HttpStatusCode.OK, rows).ConfigureAwait(false);
            }
            catch (KeyNotFoundException) { await Reply(context, HttpStatusCode.NotFound, new { error = "任务不存在。" }).ConfigureAwait(false); }
            catch (ArgumentOutOfRangeException error) { await Reply(context, HttpStatusCode.BadRequest, new { error = error.Message }).ConfigureAwait(false); }
        });

        group.MapGet("/export", async context =>
        {
            var owner = resolveOwner(context);
            if (!Guid.TryParse(context.Request.Query["id"], out var id))
            { context.Response.StatusCode = 400; return; }
            if (!int.TryParse(context.Request.Query["category"], out var category)) category = 0;
            try
            {
                var extension = category == 0 ? "zip" : "txt";
                var contentType = category == 0 ? "application/zip" : "text/plain; charset=utf-8";
                context.Response.ContentType = contentType;
                context.Response.Headers.ContentDisposition = $"attachment; filename=\"export.{extension}\"";
                await facade.ExportAsync(owner, id, (ResultCategory)category, context.Response.Body,
                    context.RequestAborted).ConfigureAwait(false);
            }
            catch (KeyNotFoundException) { context.Response.StatusCode = 404; }
        });
    }

    private static async Task<T?> ReadAsync<T>(HttpContext context) where T : class
    {
        try { return await JsonSerializer.DeserializeAsync<T>(context.Request.Body, Format, context.RequestAborted).ConfigureAwait(false); }
        catch (JsonException) { return null; }
    }

    private static async Task Reply(HttpContext context, HttpStatusCode status, object payload)
    {
        context.Response.StatusCode = (int)status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(payload, Format, context.RequestAborted).ConfigureAwait(false);
    }
}
