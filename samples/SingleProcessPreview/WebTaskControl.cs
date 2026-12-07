using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace SingleProcessPreview;

// The contract has no server paths, file names, authentication protocols or remote targets.
internal sealed record WebTaskCommand(string Action, int Rows = 1, int Concurrency = 3,
    int TimeoutSeconds = 5, int Retries = 1, int Speed = 0, bool AutoPrefetch = true)
{
    public int HeaderUses { get; init; } = 5;
    public int DeviceUses { get; init; } = 29;
}

internal sealed record WebTaskRow(int Number, string Account, string Password, string Outcome,
    string Reason, int Retries, long Milliseconds, int DeviceLabel, int RouteLabel)
{
    public int TimeoutCount { get; init; }
    public int UseCount { get; init; }
    public int Unavailable503Count { get; init; }
    public bool Final503 { get; init; }
    public int IngressFaultCount { get; init; }
    public bool FinalIngressFault { get; init; }
    public string BusinessCode { get; init; } = "";
    public string Stage { get; init; } = "";
    public string TimeoutDetail { get; init; } = "";
    public string DeviceModel { get; init; } = "";
    public string OsVersion { get; init; } = "";
    public string DeviceId { get; init; } = "";
}

internal sealed record WebTaskState(string Selection, int Rows, int Concurrency, int TimeoutSeconds, int Retries,
    int Speed, bool AutoPrefetch, bool CanStart, bool CanPause, bool CanResume, bool CanStop, bool CanClear,
    WebTaskRow[] Items)
{
    public bool CanExport { get; init; }
    public int HeaderUses { get; init; } = 5;
    public int DeviceUses { get; init; } = 29;
}

internal sealed partial class PreviewServer
{
    private const int MaxCommand = 512;
    private readonly SemaphoreSlim exportGate = new(1, 1);
    private readonly SemaphoreSlim uploadGate = new(1, 1);
    private readonly SemaphoreSlim controlGate = new(1, 1);
    private readonly CancellationTokenSource controlLifetime = new();
    private readonly DashboardForm? dashboard;

    // All routes first pass the host, peer and session checks. No request supplies a local path.
    private async Task TaskApiAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        string path = request.Path.Value ?? "";
        bool upload = path == "/task/upload" && HttpMethods.IsPost(request.Method);
        bool command = path == "/task/control" && HttpMethods.IsPost(request.Method);
        const string prefix = "/task/state/";
        bool read = HttpMethods.IsGet(request.Method) && path.StartsWith(prefix, StringComparison.Ordinal) &&
            path.Length == prefix.Length + 1 && path[^1] is >= '0' and <= '8';
        const string exportPrefix = "/task/export/";
        bool export = HttpMethods.IsGet(request.Method) && path.StartsWith(exportPrefix, StringComparison.Ordinal) &&
            path.Length == exportPrefix.Length + 1 && path[^1] is >= '0' and <= '8';
        if (!upload && !command && !read && !export) { response.StatusCode = 404; return; }
        if ((!read && !export && !SameOrigin(request)) || ((read || export) && !SafeRead(request)))
        { response.StatusCode = 403; return; }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, controlLifetime.Token);
        budget.CancelAfter(export ? TimeSpan.FromMinutes(30) : upload ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(6));
        var token = budget.Token;
        SemaphoreSlim? acquired = null;
        try
        {
            if (!read && !export)
            {
                bool typeOk = upload
                    ? IsTextUpload(request.ContentType)
                    : string.Equals(request.ContentType, "application/json", StringComparison.OrdinalIgnoreCase);
                if (!typeOk) { response.StatusCode = 415; return; }
                if (request.ContentLength is null or <= 0) { response.StatusCode = 400; return; }
                long maximum = upload ? WebUploadFile.MaxBytes : MaxCommand;
                if (request.ContentLength > maximum)
                { response.Headers["Connection"] = "close"; response.StatusCode = 413; return; }
                // Retain the global 128-byte Kestrel limit for all unrelated routes.
                var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (limit == null || limit.IsReadOnly) { response.StatusCode = 503; return; }
                limit.MaxRequestBodySize = maximum;
            }
            if (dashboard is null) { response.StatusCode = 503; return; }

            if (export)
            {
                if (!exportGate.Wait(0)) { response.StatusCode = 429; return; }
                acquired = exportGate;
                int category = path[^1] - '0';
                var source = await OnUiAsync(() => dashboard.CaptureExport(category), token).ConfigureAwait(false);
                if (source == null) { response.StatusCode = 409; return; }
                string tmp = Path.Combine(PortableStorage.Current.TempPath, $"preview-export-{Guid.NewGuid():N}.part");
                try
                {
                    await Task.Run(() => source.Write(tmp, token), token).ConfigureAwait(false);
                    await using var stream = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read,
                        65536, FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
                    response.ContentType = category == 0 ? "application/zip" : "text/plain; charset=utf-8";
                    response.Headers["Content-Disposition"] = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(source.FileName);
                    response.ContentLength = stream.Length;
                    using var sending = DebugTrace.Measure("web.export.send", stream.Length);
                    try { await stream.CopyToAsync(response.Body, 65536, token).ConfigureAwait(false); }
                    catch { sending.Fail(); throw; }
                }
                finally
                {
                    try { File.Delete(tmp); }
                    catch (IOException) { PreviewLog.App.Record(PreviewEvent.WebError); }
                    catch (UnauthorizedAccessException) { PreviewLog.App.Record(PreviewEvent.WebError); }
                }
                return;
            }
            if (upload)
            {
                if (!uploadGate.Wait(0)) { response.StatusCode = 429; return; }
                acquired = uploadGate;
                bool ready = await OnUiAsync(() => dashboard.GetWebState(0).CanClear, token).ConfigureAwait(false);
                if (!ready) { response.StatusCode = 409; return; }
                WebUploadFile? draft = await WebUploadFile.ReceiveAsync(request.Body, request.ContentLength!.Value, token).ConfigureAwait(false);
                int rows = draft.Rows;
                try
                {
                    var selected = draft;
                    if (!await OnUiAsync(() => dashboard.AcceptWebUpload(selected), token).ConfigureAwait(false))
                    { response.StatusCode = 409; return; }
                    draft = null; // Accepted by the desktop. Lifetime now follows its selection.
                }
                finally { draft?.Dispose(); }
                await ReplyAsync(context, new { ok = true, rows }, token).ConfigureAwait(false);
                return;
            }
            if (command)
            {
                if (!controlGate.Wait(0)) { response.StatusCode = 429; return; }
                acquired = controlGate;
                byte[] body = new byte[(int)request.ContentLength!.Value];
                await request.Body.ReadExactlyAsync(body, token).ConfigureAwait(false);
                var action = ParseCommand(body);
                if (action is null) { response.StatusCode = 400; return; }
                if (!await OnUiAsync(() => dashboard.ApplyWebCommand(action), token).ConfigureAwait(false))
                { response.StatusCode = 409; return; }
                await ReplyAsync(context, new { ok = true }, token).ConfigureAwait(false);
                return;
            }
            var state = await OnUiAsync(() => dashboard.GetWebState(path[^1] - '0'), token).ConfigureAwait(false);
            await ReplyAsync(context, state, token).ConfigureAwait(false);
        }
        catch (JsonException) { if (!response.HasStarted) response.StatusCode = 400; }
        catch (InvalidDataException) { if (!response.HasStarted) response.StatusCode = 400; }
        catch (EndOfStreamException) { if (!response.HasStarted) response.StatusCode = 400; }
        catch (OperationCanceledException) { if (!response.HasStarted) response.StatusCode = 408; }
        catch (IOException) { if (!response.HasStarted) response.StatusCode = 503; }
        catch (UnauthorizedAccessException) { if (!response.HasStarted) response.StatusCode = 503; }
        catch (InvalidOperationException) { if (!response.HasStarted) response.StatusCode = 503; }
        finally { acquired?.Release(); }
    }

    private static Task ReplyAsync<T>(HttpContext context, T data, CancellationToken token)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        return JsonSerializer.SerializeAsync(context.Response.Body, data, Json, token);
    }

    private static bool IsTextUpload(string? value)
    {
        if (value == null) return false;
        var pieces = value.Split(';', 3, StringSplitOptions.TrimEntries);
        return pieces[0].Equals("text/plain", StringComparison.OrdinalIgnoreCase) &&
            (pieces.Length == 1 || (pieces.Length == 2 &&
            pieces[1].Equals("charset=utf-8", StringComparison.OrdinalIgnoreCase)));
    }

    private static WebTaskCommand? ParseCommand(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("action", out var verb) ||
            verb.ValueKind != JsonValueKind.String) return null;
        var action = verb.GetString();
        if (action is "pause" or "resume" or "stop" or "clear")
            return root.EnumerateObject().Count() == 1 ? new WebTaskCommand(action) : null;
        if (action != "start") return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in root.EnumerateObject())
            if (!names.Add(field.Name) || field.Name is not ("action" or "rows" or "concurrency" or "timeoutSeconds"
                or "retries" or "speed" or "autoPrefetch" or "headerUses" or "deviceUses")) return null;
        bool Number(string key, int min, int max, out int result, int fallback = -1)
        {
            result = fallback;
            if (!root.TryGetProperty(key, out var e)) return fallback >= min && fallback <= max;
            return e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out result) && result >= min && result <= max;
        }
        if (!Number("rows", 1, 10_000_000, out int rows) || !Number("concurrency", 1, 256, out int slots) ||
            !Number("timeoutSeconds", 1, 6, out int timeout) || !Number("retries", 0, 3, out int retries) ||
            !Number("speed", 0, 4, out int speed) || !Number("headerUses", 1, 1000, out int headers, 5) ||
            !Number("deviceUses", 1, 1000, out int devices, 29) || !root.TryGetProperty("autoPrefetch", out var auto) ||
            auto.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
        return new("start", rows, slots, timeout, retries, speed, auto.GetBoolean())
            { HeaderUses = headers, DeviceUses = devices };
    }

    // Cancel an unstarted UI callback without applying a timed-out request later.
    // A callback already executing owns its upload until its synchronous acceptance decision completes.
    private async Task<T> OnUiAsync<T>(Func<T> action, CancellationToken token)
    {
        using var span = DebugTrace.Measure("web.ui.dispatch");
        var window = dashboard ?? throw new InvalidOperationException();
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        int phase = 0;
        using var registration = token.Register(() =>
        {
            if (Interlocked.CompareExchange(ref phase, 2, 0) == 0) result.TrySetCanceled(token);
        });
        token.ThrowIfCancellationRequested();
        window.BeginInvoke(new Action(() =>
        {
            if (Interlocked.CompareExchange(ref phase, 1, 0) != 0) return;
            try
            {
                token.ThrowIfCancellationRequested();
                if (window.IsDisposed || window.Disposing || Volatile.Read(ref stopping) != 0)
                    throw new InvalidOperationException();
                result.TrySetResult(action());
            }
            catch (OperationCanceledException) { result.TrySetCanceled(token); }
            catch (Exception e) { result.TrySetException(e); }
        }));
        try { return await result.Task.ConfigureAwait(false); }
        catch { span.Fail(); throw; }
    }
}
