using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Node.Contracts.Ui;

namespace OfflineTaskUi;

/// <summary>Mounts the offline task page on an already authenticated host. It creates no listener.</summary>
public static class TaskWeb
{
    private const int CommandLimit = 4096;
    private const int UploadLimit = 384 * 1024 * 1024;
    private static readonly object OwnerKey = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 16,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private sealed record StartRequest(Guid SourceId, SimulationOptions? Options);

    // resolveOwner must resolve a verified host session. The host also validates allowed Host
    // headers when binding on a network. Caller input (including an owner header) is not authority.
    // The optional adapter stages only synthetic TXT, validates it and owns its lifetime.
    // It returns an opaque source ID bound to this owner. No browser path is accepted.
    public static void Map(IEndpointRouteBuilder endpoints, ITaskFacade tasks, Func<HttpContext, Guid?> resolveOwner,
        Func<Guid, Stream, CancellationToken, Task<Guid>>? stageSyntheticUpload = null)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(resolveOwner);
        var group = endpoints.MapGroup("/offline");
        group.AddEndpointFilter(async (invocation, next) =>
        {
            var ctx = invocation.HttpContext;
            ctx.Response.Headers["Cache-Control"] = "no-store";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            var owner = resolveOwner(ctx);
            if (owner is null || owner.Value == Guid.Empty) return Results.Unauthorized();
            if (HttpMethods.IsPost(ctx.Request.Method) && !IsSameOrigin(ctx.Request)) return Results.StatusCode(403);
            ctx.Items[OwnerKey] = owner.Value;
            try { return await next(invocation); }
            catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested) { return Results.Empty; }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AccessViolationException))
            {
                if (ctx.Response.HasStarted) { ctx.Abort(); return Results.Empty; }
                ctx.Response.Headers.Remove("Content-Disposition");
                ctx.Response.ContentType = null;
                return Results.StatusCode(ex switch
                {
                    KeyNotFoundException or FileNotFoundException or UnauthorizedAccessException => 404,
                    BadHttpRequestException bad => bad.StatusCode,
                    InvalidOperationException => 409,
                    ArgumentException or JsonException or InvalidDataException => 400,
                    _ => 500
                });
            }
        });

        group.MapGet("/", (HttpContext ctx) =>
        {
            ctx.Response.Headers["Content-Security-Policy"] =
                "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            var html = typeof(TaskWeb).Assembly.GetManifestResourceStream("OfflineTaskUi.task.html")
                ?? throw new InvalidOperationException("Embedded task page is missing.");
            return Results.Stream(html, "text/html; charset=utf-8");
        });

        group.MapPost("/sources", async (HttpContext ctx) =>
        {
            if (stageSyntheticUpload == null) return Results.StatusCode(501);
            int status = ValidateBody(ctx, "text/plain", UploadLimit);
            if (status != 0) return Results.StatusCode(status);
            var id = await stageSyntheticUpload(Owner(ctx), ctx.Request.Body, ctx.RequestAborted);
            if (id == Guid.Empty) return Results.StatusCode(409);
            return Results.Json(new { sourceId = id }, Json, statusCode: 201);
        });
        group.MapPost("/tasks", async (HttpContext ctx) =>
        {
            int status = ValidateBody(ctx, "application/json", CommandLimit);
            if (status != 0) return Results.StatusCode(status);
            var body = await JsonSerializer.DeserializeAsync<StartRequest>(ctx.Request.Body, Json, ctx.RequestAborted);
            var options = body?.Options ?? new SimulationOptions();
            if (body == null || body.SourceId == Guid.Empty || !IsValid(options)) return Results.BadRequest();
            var task = tasks.StartSimulation(Owner(ctx), body.SourceId, options);
            return Results.Json(task, Json, statusCode: 202);
        });
        group.MapPost("/tasks/{id:guid}/pause", async (HttpContext ctx, Guid id) =>
        {
            int status = ValidateBody(ctx, "application/json", CommandLimit);
            if (status != 0) return Results.StatusCode(status);
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, new JsonDocumentOptions { MaxDepth = 2 },ctx.RequestAborted);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 1 ||
                !root.TryGetProperty("paused", out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Results.BadRequest();
            return Results.Json(tasks.Pause(Owner(ctx), id, value.GetBoolean()), Json);
        });
        group.MapPost("/tasks/{id:guid}/cancel", (HttpContext ctx, Guid id) =>
            Results.Json(tasks.Cancel(Owner(ctx), id), Json));
        group.MapGet("/tasks/{id:guid}", (HttpContext ctx, Guid id) =>
            Results.Json(tasks.Snapshot(Owner(ctx), id), Json));
        group.MapGet("/tasks/{id:guid}/rows", async (HttpContext ctx, Guid id) =>
        {
            var q = ctx.Request.Query;
            if (!Integer(q,"category",0,0,(int)ResultCategory.Skipped,out int cat) || !Integer(q,"page",0,0,int.MaxValue,out int page) ||
                !Integer(q,"size",100,1,100,out int size)) return Results.BadRequest();
            var rows = await tasks.PageAsync(Owner(ctx), id, (ResultCategory)cat, page, size, ctx.RequestAborted);
            return Results.Json(rows, Json);
        });
        group.MapGet("/tasks/{id:guid}/export", async (HttpContext ctx, Guid id) =>
        {
            if (!Integer(ctx.Request.Query, "category", 0, 0, (int)ResultCategory.Skipped, out int cat)) return Results.BadRequest();
            Guid owner = Owner(ctx);
            // Verify ownership before setting attachment headers or writing any response bytes.
            _ = tasks.Snapshot(owner, id);
            var stamp = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd_HH-mm-ss");
            ctx.Response.ContentType = cat == 0 ? "application/zip" : "text/plain; charset=utf-8";
            ctx.Response.Headers["Content-Disposition"] = cat == 0
                ? $"attachment; filename={stamp}_全部结果_账号密码.zip"
                : $"attachment; filename={stamp}_结果-{cat}_账号密码.txt";
            await tasks.ExportAsync(owner, id, (ResultCategory)cat, ctx.Response.Body, ctx.RequestAborted);
            return Results.Empty;
        });
    }

    private static Guid Owner(HttpContext ctx) => (Guid)ctx.Items[OwnerKey]!;
    private static bool IsSameOrigin(HttpRequest req)
    {
        var origins = req.Headers["Origin"];
        return origins.Count == 1 && string.Equals(origins[0], req.Scheme + "://" + req.Host.Value,
            StringComparison.OrdinalIgnoreCase);
    }
    private static int ValidateBody(HttpContext ctx, string mediaType, long limit)
    {
        if (!string.Equals(ctx.Request.ContentType?.Split(';', 2)[0].Trim(), mediaType, StringComparison.OrdinalIgnoreCase)) return 415;
        if (ctx.Request.ContentLength is not long length) return 411;
        if (length < 1) return 400;
        if (length > limit) return 413;
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
            feature.MaxRequestBodySize = limit;
        return 0;
    }
    private static bool IsValid(SimulationOptions o) => o.Concurrency is >= 1 and <= 256 &&
        o.TimeoutSeconds is null or (>= 1 and <= 300) && o.Retries is null or (>= 0 and <= 5) && o.Speed is >= 0 and <= 4 &&
        o.HeaderUses is null or (>= 1 and <= 1000000) && o.DeviceUses is null or (>= 1 and <= 1000000) && SimulationOptions.IsValidWindow(o.MaxUnacknowledged);
    private static bool Integer(IQueryCollection query, string key, int fallback, int min, int max, out int n)
    {
        n = fallback;
        return !query.TryGetValue(key, out var raw) || (raw.Count == 1 &&
            int.TryParse(raw[0], NumberStyles.None, CultureInfo.InvariantCulture, out n) && n >= min && n <= max);
    }
}
