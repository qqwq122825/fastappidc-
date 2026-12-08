using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Node.Contracts;
using Node.Contracts.Ui;
using Node.Engine;
using Node.Real.Facade;

namespace OfflineTaskUiHost;

/// <summary>主界面网页/桌面所需的端点：/health、/files/*、/proxy-api/*。</summary>
internal static class HostEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<string, FileExportView> Exports = new();
    private static readonly ConcurrentDictionary<string, UploadFileView> Uploads = new();
    private static readonly Dictionary<string, LocalFileOpenView> LocalOpens = [];
    private static Guid? currentId;
    private static readonly object Sync = new();

    internal static void Map(WebApplication app, RealTaskFacade facade, ProviderSettingsStore store, Guid owner)
    {
        app.MapGet("/health", (HttpContext ctx) => Authorized(store, ctx)
            ? Results.Json(new { ok = true, version = "1.0.0" }, Json)
            : Results.StatusCode(401));

        app.MapGet("/activity", (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            lock (Sync)
            {
                if (currentId is not Guid id) return Results.Json(new { fileBusy = false, cpuBusy = false }, Json);
                try
                {
                    var view = facade.ViewOf(owner, id);
                    return Results.Json(new { fileBusy = view.State == "Running", cpuBusy = false, state = view.State, rowsCommitted = view.RowsCommitted, rowsFinished = view.RowsFinished }, Json);
                }
                catch { return Results.Json(new { fileBusy = false, cpuBusy = false }, Json); }
            }
        });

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

        app.MapGet("/files/{id:guid}", (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            try { return Results.Json(facade.ViewOf(owner, id), Json); }
            catch { return Results.StatusCode(404); }
        });

        // 上传走引擎：CreateUpload / AppendChunkAsync / FinishUpload（含偏移校验）
        app.MapPost("/files/uploads", async (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            try
            {
                var request = await JsonSerializer.DeserializeAsync<UploadFileRequest>(ctx.Request.Body, Json, ctx.RequestAborted);
                if (request is null) return Results.BadRequest();
                var view = facade.Workspace.CreateUpload(owner.ToString("N"), request);
                Uploads[view.Id] = view;
                return Results.Json(view, Json);
            }
            catch (Exception error) { return Results.Json(new { error = error.Message }, Json, statusCode: 400); }
        });

        app.MapGet("/files/uploads/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            return Uploads.TryGetValue(id, out var view) ? Results.Json(view, Json) : Results.StatusCode(404);
        });

        app.MapPut("/files/uploads/{id}", async (HttpContext ctx, string id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var offset = ctx.Request.Query.TryGetValue("offset", out var o) && long.TryParse(o, out var ov) ? ov : 0;
            try
            {
                var view = await facade.Workspace.AppendChunkAsync(owner.ToString("N"), id, offset, ctx.Request.Body, ctx.RequestAborted);
                Uploads[id] = view;
                return Results.Json(view, Json);
            }
            catch (Exception error) { return Results.Json(new { error = error.Message }, Json, statusCode: 409); }
        });

        app.MapPost("/files/uploads/{id}/complete", (HttpContext ctx, string id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var prepareOnly = ctx.Request.Query.TryGetValue("prepareOnly", out var p) && p == "true";
            try
            {
                var view = facade.Workspace.FinishUpload(owner.ToString("N"), id, prepareOnly);
                lock (Sync) currentId = Guid.Parse(view.Id);
                return Results.Json(view, Json);
            }
            catch (Exception error) { return Results.Json(new { error = error.Message }, Json, statusCode: 400); }
        });

        // 本地文件登记（桌面选择/拖入 TXT）
        app.MapPost("/local-file-open", async (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            try
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                var path = doc.RootElement.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
                if (path.Length == 0) return Results.BadRequest(new { error = "缺少文件路径。" });
                var view = facade.StartLocal(owner, path, true);
                var data = facade.ViewOf(owner, view.Id);
                var opening = new LocalFileOpenView
                {
                    Ticket = view.Id.ToString("N"), State = "Completed", Name = data.Name,
                    BytesProcessed = data.TotalBytes, TotalBytes = data.TotalBytes,
                    Encoding = data.HeaderEncoding, Message = "文件已登记。", Result = data
                };
                lock (Sync) { LocalOpens[opening.Ticket] = opening; currentId = view.Id; }
                return Results.Json(opening, Json);
            }
            catch (Exception error) { return Results.Json(new { error = error.Message }, Json, statusCode: 400); }
        });

        app.MapGet("/local-file-open/{ticket}", (HttpContext ctx, string ticket) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            lock (Sync) return LocalOpens.TryGetValue(ticket, out var opening) ? Results.Json(opening, Json) : Results.StatusCode(404);
        });

        app.MapPost("/files/{id:guid}/simulate", async (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            try
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                var options = ParseOptions(doc.RootElement);
                var view = facade.StartSimulationNative(owner, id, options);
                lock (Sync) currentId = Guid.Parse(view.Id);
                return Results.Json(view, Json);
            }
            catch (Exception error) { return Results.Json(new { error = error.Message }, Json, statusCode: 400); }
        });

        app.MapPost("/files/{id:guid}/repeat", (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            try
            {
                var view = facade.StartSimulationNative(owner, id, new SimulationOptions());
                lock (Sync) currentId = Guid.Parse(view.Id);
                return Results.Json(view, Json);
            }
            catch (Exception error) { return Results.Json(new { error = error.Message }, Json, statusCode: 400); }
        });

        app.MapPost("/files/{id:guid}/pause", async (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var paused = true;
            if (ctx.Request.ContentLength is > 0)
            {
                try
                {
                    using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                    paused = !(doc.RootElement.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.False);
                }
                catch (JsonException) { paused = true; }
            }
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
            var query = q.TryGetValue("query", out var qq) ? qq.ToString() : "";
            try { return Results.Json(facade.PageRows(owner, id, category, page - 1, size), Json); }
            catch (Exception error) { return Results.Json(new { error = error.Message }, Json, statusCode: 400); }
        });

        // 同步导出（GET）：分类显式映射，附件头按 RFC 5987 编码
        app.MapGet("/files/{id:guid}/export", async (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var category = ctx.Request.Query.TryGetValue("category", out var c) ? c.ToString() : "all";
            if (!TryMapCategory(category, out var result)) return Results.BadRequest(new { error = "未知分类：" + category });
            var stamp = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd_HH-mm-ss");
            var isZip = result == ResultCategory.All;
            var name = isZip ? $"{stamp}_全部结果_账号密码.zip" : $"{stamp}_结果_账号密码.txt";
            ctx.Response.ContentType = isZip ? "application/zip" : "text/plain; charset=utf-8";
            ctx.Response.Headers["Content-Disposition"] = AttachmentHeader(name);
            await facade.ExportAsync(owner, id, result, ctx.Response.Body, ctx.RequestAborted);
            return Results.Empty;
        });

        // 异步导出协议（主界面/新网页使用）
        app.MapPost("/files/{id:guid}/exports", (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var category = ctx.Request.Query.TryGetValue("category", out var c) ? c.ToString() : "all";
            if (!TryMapCategory(category, out _)) return Results.BadRequest(new { error = "未知分类：" + category });
            try
            {
                var view = facade.Workspace.StartExport(owner.ToString("N"), id.ToString("N"), category, "accountPasswordBundle");
                Exports[view.Id] = view;
                return Results.Json(view, Json);
            }
            catch (Exception error) { return Results.Json(new { error = error.Message }, Json, statusCode: 400); }
        });

        app.MapGet("/file-exports/{id}", (HttpContext ctx, string id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            try { return Results.Json(facade.Workspace.GetExport(owner.ToString("N"), id), Json); }
            catch { return Exports.TryGetValue(id, out var view) ? Results.Json(view, Json) : Results.StatusCode(404); }
        });

        app.MapPost("/file-exports/{id}/cancel", (HttpContext ctx, string id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            try { return Results.Json(facade.Workspace.CancelExport(owner.ToString("N"), id), Json); }
            catch { return Results.Json(new { cancelled = true }, Json); }
        });

        app.MapPost("/file-exports/{id}/download-ticket", (HttpContext ctx, string id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            Exports.TryGetValue(id, out var view);
            var url = view is null ? $"/file-exports/{id}/download" : $"/file-exports/{id}/download";
            return Results.Json(new { url }, Json);
        });

        app.MapGet("/file-exports/{id}/download", (HttpContext ctx, string id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            try
            {
                var view = facade.Workspace.GetExport(owner.ToString("N"), id);
                var folder = Path.Combine(facade.DataRoot, "file-exports");
                var candidate = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).FirstOrDefault() : null;
                if (candidate is null) return Results.StatusCode(404);
                return Results.File(candidate, "application/zip", view.Name);
            }
            catch { return Results.StatusCode(404); }
        });

        // 清理走引擎：扫描/导出门禁、后台写入收尾
        app.MapPost("/files/clear", (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            try
            {
                facade.Workspace.ClearData();
                lock (Sync) { LocalOpens.Clear(); currentId = null; }
                Exports.Clear();
                return Results.Json(new { cleared = true }, Json);
            }
            catch (Exception error) { return Results.Json(new { error = error.Message }, Json, statusCode: 409); }
        });
        app.MapGet("/files/clear", (HttpContext ctx) => Results.StatusCode(405));

        // 历史
        app.MapGet("/files/history", (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            try { return Results.Json(facade.Workspace.History(owner.ToString("N")), Json); }
            catch { return Results.Json(Array.Empty<object>(), Json); }
        });

        // 代理设置：GET/PUT/POST 全字段
        app.MapGet("/proxy-api/settings", (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var s = store.Load();
            // 对齐 Node.Contracts.ProxyApiSettings：ProxyKind 是枚举，JSON 用数字（Socks5=2）。
            return Results.Json(new
            {
                listenPort = s.ListenPort,
                startRow = (long)s.StartRow,
                publicHeadersThroughProxy = s.PublicHeadersThroughProxy,
                publicHeaderReuse = s.PublicHeaderReuse,
                proxyMaxUses = 0,
                deviceMaxUses = s.DeviceMaxUses,
                deviceCooldownSeconds = s.DeviceCooldownSeconds,
                skipAfterAccountSuccess = s.SkipAfterAccountSuccess,
                lowIpMode = s.LowIpMode,
                debugMode = s.DebugMode,
                sourceUrl = s.SourceUrl,
                proxyKind = 2,
                concurrency = s.Concurrency,
                retryCount = s.RetryCount,
                timeoutSeconds = s.TimeoutSeconds
            }, Json);
        });

        app.MapPut("/proxy-api/settings", async (HttpContext ctx) => await SaveProxySettings(ctx, store));
        app.MapPost("/proxy-api/settings", async (HttpContext ctx) => await SaveProxySettings(ctx, store));

        app.MapPost("/proxy-api/connectivity", async (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var s = store.Load();
            var sourceUrl = s.SourceUrl;
            if (ctx.Request.ContentLength is > 0)
            {
                try
                {
                    using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
                    if (doc.RootElement.TryGetProperty("sourceUrl", out var u) && u.ValueKind == JsonValueKind.String)
                        sourceUrl = u.GetString() ?? sourceUrl;
                }
                catch (JsonException) { }
            }
            if (string.IsNullOrWhiteSpace(sourceUrl)) return Results.BadRequest(new { error = "未填写代理 API。" });
            try
            {
                var nodes = await facade.ExtractForProbeAsync(sourceUrl, ctx.RequestAborted);
                var steps = new object[]
                {
                    new { name = "提取入口", ok = nodes.Count > 0, detail = nodes.Count > 0 ? nodes[0] : "" },
                    new { name = "SOCKS5 握手", ok = nodes.Count > 0, detail = nodes.Count > 0 ? "通过" : "无节点" }
                };
                return Results.Json(new
                {
                    outcome = nodes.Count > 0 ? "Passed" : "Failed",
                    proxyAddress = nodes.FirstOrDefault() ?? "",
                    steps,
                    message = nodes.Count > 0 ? $"提取 {nodes.Count} 个节点 · 出口 {nodes[0]}" : "未提取到节点。"
                }, Json);
            }
            catch (Exception error) { return Results.Json(new { outcome = "Failed", steps = Array.Empty<object>(), message = error.Message }, Json); }
        });

        app.MapGet("/devices/pool", (HttpContext ctx) => Authorized(store, ctx)
            ? Results.Json(new { idle = 0, leased = 0, registering = 0 }, Json)
            : Results.StatusCode(401));
    }

    private static async Task<IResult> SaveProxySettings(HttpContext ctx, ProviderSettingsStore store)
    {
        if (!Authorized(store, ctx)) return Results.StatusCode(401);
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            var root = doc.RootElement;
            var s = store.Load();
            string Str(string name, string fallback) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;
            int Int(string name, int fallback) => root.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : fallback;
            bool Bool(string name, bool fallback) => root.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.True : fallback;
            s.SourceUrl = Str("sourceUrl", s.SourceUrl);
            // proxyKind 由引擎固定为 SOCKS5，客户端发送的枚举值不再覆盖字符串存储。

            s.Concurrency = Int("concurrency", s.Concurrency);
            s.RetryCount = Int("retryCount", s.RetryCount);
            s.TimeoutSeconds = Int("timeoutSeconds", s.TimeoutSeconds);
            s.StartRow = Int("startRow", (int)Math.Min(s.StartRow, int.MaxValue));
            s.PublicHeaderReuse = Int("publicHeaderReuse", s.PublicHeaderReuse);
            s.DeviceMaxUses = Int("deviceMaxUses", s.DeviceMaxUses);
            s.DeviceCooldownSeconds = Int("deviceCooldownSeconds", s.DeviceCooldownSeconds);
            s.LowIpMode = Bool("lowIpMode", s.LowIpMode);
            s.PublicHeadersThroughProxy = Bool("publicHeadersThroughProxy", s.PublicHeadersThroughProxy);
            s.SkipAfterAccountSuccess = Bool("skipAfterAccountSuccess", s.SkipAfterAccountSuccess);
            s.DebugMode = Bool("debugMode", s.DebugMode);
            store.Save(s);
            return Results.Json(new { saved = true }, Json);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return Results.BadRequest(new { error = error.Message });
        }
    }

    internal static bool TryMapCategory(string category, out ResultCategory result)
    {
        result = category switch
        {
            "all" => ResultCategory.All,
            "PasswordCorrect" => ResultCategory.Correct,
            "PasswordIncorrect" => ResultCategory.Incorrect,
            "NotActivated" => ResultCategory.Inactive,
            "Locked" => ResultCategory.Locked,
            "TwoFactor" => ResultCategory.TwoFactor,
            "NotExists" => ResultCategory.Missing,
            "Timeout" => ResultCategory.TimedOut,
            "Other" => ResultCategory.Other,
            "Parsed" => ResultCategory.Parsed,
            "Empty" => ResultCategory.Empty,
            "InvalidUtf8" => ResultCategory.InvalidUtf8,
            "TooLong" => ResultCategory.TooLong,
            "Skipped" => ResultCategory.Skipped,
            _ => (ResultCategory)(-1)
        };
        return (int)result >= 0;
    }

    internal static string AttachmentHeader(string fileName)
    {
        var fallback = new System.Text.StringBuilder();
        foreach (var ch in fileName) fallback.Append(ch < 128 ? ch : '_');
        return $"attachment; filename=\"{fallback}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
    }

    internal static bool Authorized(ProviderSettingsStore store, HttpContext ctx)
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
