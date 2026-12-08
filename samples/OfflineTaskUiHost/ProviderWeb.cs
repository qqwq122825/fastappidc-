using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Node.Ui.Facade;

namespace OfflineTaskUiHost;

/// <summary>
/// 代理设置页与 JSON 接口。字段与桌面面板一致；离线实现只读写本地配置。
/// </summary>
internal static class ProviderWeb
{
    internal static void Map(WebApplication app, ProviderSettingsStore store)
    {
        var group = app.MapGroup("/offline");
        group.MapGet("/provider", async context =>
        {
            await ServePageAsync(context, "OfflineTaskUiHost.provider.html").ConfigureAwait(false);
        });

        group.MapGet("/provider-settings", async context =>
        {
            var settings = store.Load();
            await ReplyAsync(context, HttpStatusCode.OK, new { settings, path = store.FilePath }).ConfigureAwait(false);
        });

        group.MapPut("/provider-settings", async context =>
        {
            try
            {
                var incoming = await JsonSerializer.DeserializeAsync<ProviderSettings>(
                    context.Request.Body, Options, context.RequestAborted).ConfigureAwait(false);
                if (incoming is null)
                {
                    await ReplyAsync(context, HttpStatusCode.BadRequest, new { error = "请求体为空。" }).ConfigureAwait(false);
                    return;
                }
                incoming.Validate();
                store.Save(incoming);
                await ReplyAsync(context, HttpStatusCode.OK, new { saved = true, path = store.FilePath }).ConfigureAwait(false);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                await ReplyAsync(context, HttpStatusCode.BadRequest, new { error = error.Message }).ConfigureAwait(false);
            }
        });
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    private static async Task ReplyAsync(HttpContext context, HttpStatusCode status, object payload)
    {
        context.Response.StatusCode = (int)status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(payload, Options, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task ServePageAsync(HttpContext context, string resourceName)
    {
        await using var stream = typeof(ProviderWeb).Assembly.GetManifestResourceStream(resourceName);
        if (stream is null) { context.Response.StatusCode = 404; return; }
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await stream.CopyToAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }
}
