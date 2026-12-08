using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Node.Contracts.Ui;
using Node.Real.Facade;

namespace OfflineTaskUiHost;

/// <summary>代理设置、测试与分类计数的网页端点，挂在与任务页相同的 /offline 组。</summary>
internal static class ProviderWeb
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Map(WebApplication app, RealTaskFacade facade, ProviderSettingsStore store, Guid owner)
    {
        var group = app.MapGroup("/offline");

        group.MapGet("/settings", (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            return Results.Json(Redact(store.Load()), Json);
        });

        group.MapPut("/settings", async (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            try
            {
                var settings = await JsonSerializer.DeserializeAsync<ProviderSettings>(ctx.Request.Body, Json, ctx.RequestAborted);
                if (settings is null) return Results.BadRequest(new { error = "请求体为空。" });
                settings.Validate();
                // 网页只提交任务字段；端口/密码/外部访问由桌面设置对话框单独管理，这里保留现有值。
                var existing = store.Load();
                settings.ListenPort = existing.ListenPort;
                settings.AccessPassword = existing.AccessPassword;
                settings.ExternalHttp = existing.ExternalHttp;
                store.Save(settings);
                return Results.Json(new { saved = true }, Json);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = error.Message });
            }
        });

        group.MapPost("/settings/probe", async (HttpContext ctx) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            var settings = store.Load();
            if (string.IsNullOrWhiteSpace(settings.SourceUrl)) return Results.BadRequest(new { error = "未填写代理 API。" });
            try
            {
                var nodes = await facade.ExtractForProbeAsync(settings.SourceUrl, ctx.RequestAborted);
                return Results.Json(new { ok = true, count = nodes.Count, first = nodes.FirstOrDefault() }, Json);
            }
            catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException)
            {
                return Results.Json(new { ok = false, error = error.Message }, Json, statusCode: 503);
            }
        });

        group.MapGet("/tasks/{id:guid}/counts", (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            return Results.Json(new { counts = facade.Counts(owner, id), rate = facade.RowsPerSecond(owner, id), totalKnown = facade.TotalKnown(owner, id), rowsRead = facade.RowsRead(owner, id) }, Json);
        });

        group.MapGet("/tasks/{id:guid}/status", (HttpContext ctx, Guid id) =>
        {
            if (!Authorized(store, ctx)) return Results.StatusCode(401);
            return Results.Json(facade.StatusText(owner, id), Json);
        });
    }

    private static bool Authorized(ProviderSettingsStore store, HttpContext ctx)
    {
        var password = store.Load().AccessPassword;
        if (string.IsNullOrEmpty(password)) return true; // 未设密码：仅回环
        return string.Equals(ctx.Request.Headers["X-Node-Password"].ToString(), password, StringComparison.Ordinal);
    }

    private static ProviderSettings Redact(ProviderSettings settings) => new()
    {
        SourceUrl = Mask(settings.SourceUrl),
        Concurrency = settings.Concurrency,
        RetryCount = settings.RetryCount,
        TimeoutSeconds = settings.TimeoutSeconds,
        StartRow = settings.StartRow,
        PublicHeaderReuse = settings.PublicHeaderReuse,
        DeviceMaxUses = settings.DeviceMaxUses,
        DeviceCooldownSeconds = settings.DeviceCooldownSeconds,
        LowIpMode = settings.LowIpMode,
        PublicHeadersThroughProxy = settings.PublicHeadersThroughProxy,
        SkipAfterAccountSuccess = settings.SkipAfterAccountSuccess,
        DebugMode = settings.DebugMode,
        // 敏感字段不回显，避免泄露密钥/口令。
        ListenPort = 0,
        AccessPassword = "",
        ExternalHttp = settings.ExternalHttp
    };

    private static string Mask(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= 12) return value;
        return value[..6] + "…" + value[^4..];
    }
}
