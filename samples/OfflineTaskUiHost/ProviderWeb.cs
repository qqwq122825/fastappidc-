using System.Net;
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

        group.MapGet("/settings", () => Results.Json(store.Load(), Json));

        group.MapPut("/settings", async (HttpContext ctx) =>
        {
            try
            {
                var settings = await JsonSerializer.DeserializeAsync<ProviderSettings>(ctx.Request.Body, Json, ctx.RequestAborted);
                if (settings is null) return Results.BadRequest(new { error = "请求体为空。" });
                settings.Validate();
                store.Save(settings);
                return Results.Json(new { saved = true, path = store.FilePath }, Json);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                return Results.BadRequest(new { error = error.Message });
            }
        });

        group.MapPost("/settings/probe", async (HttpContext ctx) =>
        {
            var settings = store.Load();
            if (string.IsNullOrWhiteSpace(settings.SourceUrl)) return Results.BadRequest(new { error = "未填写代理 API。" });
            try
            {
                // 提取 1 个节点验证接口连通，不启动账号校验。
                var nodes = await facade.ExtractForProbeAsync(settings.SourceUrl, ctx.RequestAborted);
                return Results.Json(new { ok = true, count = nodes.Count, first = nodes.FirstOrDefault() }, Json);
            }
            catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException)
            {
                return Results.Json(new { ok = false, error = error.Message }, Json, statusCode: 503);
            }
        });

        group.MapGet("/tasks/{id:guid}/counts", (Guid id) =>
            Results.Json(new { counts = facade.Counts(owner, id), rate = facade.RowsPerSecond(owner, id) }, Json));

        group.MapGet("/tasks/{id:guid}/status", (Guid id) => Results.Json(facade.StatusText(owner, id), Json));
    }
}
