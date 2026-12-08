using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Node.Contracts;
using Node.Contracts.Ui;
using Node.Real.Facade;

namespace OfflineTaskUiHost;

/// <summary>主界面网页所需的端点：/health、/files/*、/proxy-api/*。</summary>
internal static class HostEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed class UploadState { public string Path { get; set; } = ""; public long Received { get; set; } public string State { get; set; } = "Uploading"; }
    private static readonly Dictionary<string, UploadState> Uploads = [];
    private static Guid? currentId;
    private static readonly object Sync = new();

    internal static void Map(WebApplication app, RealTaskFacade facade, ProviderSettingsStore store, Guid owner, string uploadRoot)
    {
        Directory.CreateDirectory(uploadRoot);

        app.MapGet("/health", (HttpContext ctx) => Authorized(store, ctx)
            ? Results.Json(new { ok = true, version = "1.0.0" }, Json)
            : Results.StatusCode(401));

        app.MapGet("/files/current", (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            lock (Sync)
            {
                if (currentId is not Guid id) return Results.StatusCode(404);
                try { return Results.Json(facade.ViewOf(owner, id), Json); }
                catch { currentId = null; return Results.StatusCode(404); }
            }
        });

        app.MapPost("/files/uploads", async (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var id = Guid.NewGuid().ToString("N");
            var path = Path.Combine(uploadRoot, id + ".txt");
            await File.WriteAllBytesAsync(path, []);
            lock (Sync) Uploads[id] = new UploadState { Path = path };
            return Results.Json(new { id, received = 0L, chunkSize = 4 * 1024 * 1024, state = "Uploading" }, Json);
        });

        app.MapGet("/files/uploads/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            lock (Sync) return Uploads.TryGetValue(id, out var s)
                ? Results.Json(new { id, received = s.Received, chunkSize = 4 * 1024 * 1024, state = s.State }, Json)
                : Results.StatusCode(404);
        });

        app.MapPut("/files/uploads/{id}", async (HttpContext ctx, string id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            UploadState? state;
            lock (Sync) Uploads.TryGetValue(id, out state);
            if (state is null) return Results.StatusCode(404);
            await using (var file = new FileStream(state.Path, FileMode.Append, FileAccess.Write, FileShare.Read))
                await ctx.Request.Body.CopyToAsync(file, ctx.RequestAborted);
            lock (Sync) state.Received = new FileInfo(state.Path).Length;
            return Results.Json(new { id, received = state.Received, chunkSize = 4 * 1024 * 1024, state = state.State }, Json);
        });

        app.MapPost("/files/uploads/{id}/complete", (HttpContext ctx, string id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            UploadState? state;
            lock (Sync) Uploads.TryGetValue(id, out state);
            if (state is null) return Results.StatusCode(404);
            try
            {
                var handle = facade.StartLocal(owner, state.Path, true);
                lock (Sync) { state.State = "Completed"; currentId = handle.Id; }
                return Results.Json(facade.ViewOf(owner, handle.Id), Json);
            }
            catch (Exception error) { return Results.Json(new { error = error.Message }, Json, statusCode: 400); }
        });

        app.MapPost("/files/{id:guid}/simulate", async (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            try
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                var options = ParseOptions(doc.RootElement);
                var view = facade.StartSimulationNative(owner, id, options);
                lock (Sync) currentId = id;
                return Results.Json(view, Json);
            }
            catch (Exception error) { return Results.Json(new { error = error.Message }, Json, statusCode: 400); }
        });

        app.MapPost("/files/{id:guid}/pause", async (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var paused = doc.RootElement.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.True;
            facade.Pause(owner, id, paused);
            return Results.Json(facade.ViewOf(owner, id), Json);
        });

        app.MapPost("/files/{id:guid}/resume", (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            facade.Pause(owner, id, false);
            return Results.Json(facade.ViewOf(owner, id), Json);
        });

        app.MapPost("/files/{id:guid}/cancel", (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            facade.Cancel(owner, id);
            return Results.Json(facade.ViewOf(owner, id), Json);
        });

        app.MapGet("/files/{id:guid}/rows", (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var q = ctx.Request.Query;
            var category = q.TryGetValue("category", out var c) && !string.IsNullOrEmpty(c) ? c.ToString() : "all";
            if (category == "0") category = "all";
            var page = q.TryGetValue("page", out var p) && int.TryParse(p, out var pv) ? Math.Max(1, pv) : 1;
            var size = q.TryGetValue("size", out var s) && int.TryParse(s, out var sv) ? Math.Clamp(sv, 1, 100) : 100;
            try { return Results.Json(facade.PageRows(owner, id, category, page - 1, size), Json); }
            catch (Exception error) { return Results.Json(new { error = error.Message }, Json, statusCode: 400); }
        });

        app.MapGet("/files/{id:guid}/export", async (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var category = ctx.Request.Query.TryGetValue("category", out var c) ? c.ToString() : "all";
            var result = category == "all" ? ResultCategory.All : ResultCategory.Correct;
            var stamp = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd_HH-mm-ss");
            ctx.Response.ContentType = category == "all" ? "application/zip" : "text/plain; charset=utf-8";
            ctx.Response.Headers["Content-Disposition"] = category == "all"
                ? $"attachment; filename={stamp}_全部结果_账号密码.zip"
                : $"attachment; filename={stamp}_结果_账号密码.txt";
            await facade.ExportAsync(owner, id, result, ctx.Response.Body, ctx.RequestAborted);
            return Results.Empty;
        });

        app.MapGet("/files/clear", (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            lock (Sync) { Uploads.Clear(); currentId = null; }
            try
            {
                foreach (var dir in new[] { "tasks", "file-cache", "uploads" })
                {
                    var path = Path.Combine(Path.GetDirectoryName(uploadRoot)!, dir);
                    if (Directory.Exists(path)) Directory.Delete(path, true);
                }
            }
            catch { }
            return Results.Json(new { cleared = true }, Json);
        });

        app.MapGet("/proxy-api/settings", (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var s = store.Load();
            return Results.Json(new { sourceUrl = s.SourceUrl, concurrency = s.Concurrency, lowIpMode = s.LowIpMode }, Json);
        });

        app.MapPut("/proxy-api/settings", async (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var s = store.Load();
            if (doc.RootElement.TryGetProperty("sourceUrl", out var u) && u.ValueKind == JsonValueKind.String) s.SourceUrl = u.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("concurrency", out var c) && c.TryGetInt32(out var cv)) s.Concurrency = Math.Clamp(cv, 1, 8192);
            if (doc.RootElement.TryGetProperty("lowIpMode", out var l)) s.LowIpMode = l.ValueKind == JsonValueKind.True;
            s.ListenPort = store.Load().ListenPort; s.AccessPassword = store.Load().AccessPassword; s.ExternalHttp = store.Load().ExternalHttp;
            store.Save(s);
            return Results.Json(new { saved = true }, Json);
        });

        app.MapPost("/proxy-api/connectivity", async (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var s = store.Load();
            if (string.IsNullOrWhiteSpace(s.SourceUrl)) return Results.BadRequest(new { error = "未填写代理 API。" });
            try { var nodes = await facade.ExtractForProbeAsync(s.SourceUrl, ctx.RequestAborted); return Results.Json(new { ok = true, count = nodes.Count, first = nodes.FirstOrDefault() }, Json); }
            catch (Exception error) { return Results.Json(new { ok = false, error = error.Message }, Json, statusCode: 503); }
        });

        app.MapGet("/devices/pool", (HttpContext ctx) => Authorized(store, ctx)
            ? Results.Json(new { idle = 0, leased = 0, registering = 0 }, Json)
            : Results.StatusCode(401));
    }

    private static bool Authorized(ProviderSettingsStore store, HttpContext ctx)
    {
        var password = store.Load().AccessPassword;
        if (string.IsNullOrEmpty(password)) return true;
        return string.Equals(ctx.Request.Headers["X-Node-Token"].ToString(), password, StringComparison.Ordinal);
    }

    private static SimulationOptions ParseOptions(JsonElement root)
    {
        int Int(string name, int fallback) => root.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : fallback;
        return new SimulationOptions(
            Concurrency: Int("concurrency", 3000),
            TimeoutSeconds: Int("timeoutSeconds", 15),
            Retries: Int("retryCount", 3),
            HeaderUses: Int("publicHeaderReuse", 5),
            DeviceUses: Int("deviceMaxUses", 29));
    }
}
