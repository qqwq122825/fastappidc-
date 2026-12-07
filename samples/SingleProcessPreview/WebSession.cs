using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;

namespace SingleProcessPreview;

internal sealed partial class PreviewServer
{
    private readonly object sessionLock = new();
    private readonly byte[] passwordHash;
    // Cookies are scoped to hosts, not ports. Keep independent preview instances separate.
    private readonly string cookieName = "PreviewSession_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
    private readonly Dictionary<string, DateTimeOffset> sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<IPAddress, int> attempts = new();
    private int failureTotal;
    private long windowStart = Environment.TickCount64;
    private static string RequestOrigin(HttpRequest request) => "http://" + request.Host.Value;
    private static bool SameOrigin(HttpRequest request) =>
        string.Equals(request.Headers["Origin"].ToString(), RequestOrigin(request), StringComparison.Ordinal) &&
        !string.Equals(request.Headers["Sec-Fetch-Site"].ToString(), "cross-site", StringComparison.OrdinalIgnoreCase);
    private static bool SafeRead(HttpRequest request)
    {
        // In particular, a same-site page on a different port may possess our cookie.
        // Browsers supply Fetch Metadata even when GET navigation omits Origin.
        string source = request.Headers["Sec-Fetch-Site"].ToString();
        return (source is "" or "none" or "same-origin") &&
            (!request.Headers.ContainsKey("Origin") || SameOrigin(request));
    }
    private static bool ValidPassword(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 64 &&
        Encoding.UTF8.GetByteCount(value) <= 128;
    private static CookieOptions Cookie() => new() { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true };

    private bool Authenticated(HttpRequest request)
    {
        var supplied = request.Headers["X-Preview-Key"].ToString();
        if (supplied.Length == secret.Length &&
            CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(supplied), secret)) return true;
        if (!request.Cookies.TryGetValue(cookieName, out var id) || id.Length != 43) return false;
        lock (sessionLock)
        {
            if (!sessions.TryGetValue(id, out var until)) return false;
            if (until > DateTimeOffset.UtcNow) return true;
            sessions.Remove(id);
            return false;
        }
    }

    private async Task SessionApiAsync(HttpContext context)
    {
        var r = context.Request;
        var res = context.Response;
        if (r.Path == "/auth" && HttpMethods.IsGet(r.Method))
        {
            if (!SafeRead(r)) { res.StatusCode = 403; return; }
            await ReplyAsync(context, new { authenticated = Authenticated(r) }, context.RequestAborted);
            return;
        }
        if (!HttpMethods.IsPost(r.Method) || (r.Path != "/login" && r.Path != "/logout"))
        { res.StatusCode = 404; return; }
        if (!SameOrigin(r)) { res.StatusCode = 403; return; }
        if (r.Path == "/logout")
        {
            if (r.Headers.ContainsKey("Transfer-Encoding") || r.ContentLength > 128)
            { res.Headers["Connection"] = "close"; res.StatusCode = 413; return; }
            if (r.Cookies.TryGetValue(cookieName, out var old) && old.Length == 43)
                lock (sessionLock) sessions.Remove(old);
            res.Cookies.Delete(cookieName, Cookie());
            await ReplyAsync(context, new { ok = true }, context.RequestAborted);
            return;
        }
        if (!string.Equals(r.ContentType, "application/json", StringComparison.OrdinalIgnoreCase))
        { res.StatusCode = 415; return; }
        if (r.ContentLength is null or <= 0) { res.StatusCode = 400; return; }
        if (r.ContentLength > 1024) { res.Headers["Connection"] = "close"; res.StatusCode = 413; return; }
        var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit == null || limit.IsReadOnly) { res.StatusCode = 503; return; }
        limit.MaxRequestBodySize = 1024;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, controlLifetime.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        var bytes = new byte[(int)r.ContentLength.Value];
        try
        {
            await r.Body.ReadExactlyAsync(bytes, budget.Token);
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
            var obj = doc.RootElement;
            if (obj.ValueKind != JsonValueKind.Object || obj.EnumerateObject().Count() != 1 ||
                !obj.TryGetProperty("password", out var input) || input.ValueKind != JsonValueKind.String)
            { res.StatusCode = 400; return; }
            string? password = input.GetString();
            string? newId;
            int status = TryLogin(context.Connection.RemoteIpAddress!, password, out newId);
            if (status != 200)
            {
                if (status == 429) res.Headers["Retry-After"] = "60";
                res.StatusCode = status; return;
            }
            res.Cookies.Append(cookieName, newId!, Cookie());
            await ReplyAsync(context, new { ok = true }, budget.Token);
        }
        catch (JsonException) { if (!res.HasStarted) res.StatusCode = 400; }
        catch (EndOfStreamException) { if (!res.HasStarted) res.StatusCode = 400; }
        catch (OperationCanceledException) { if (!res.HasStarted) res.StatusCode = 408; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private int TryLogin(IPAddress peer, string? input, out string? session)
    {
        session = null;
        lock (sessionLock)
        {
            if (Volatile.Read(ref stopping) != 0) return 410;
            if (Environment.TickCount64 - windowStart >= 60_000)
            { attempts.Clear(); failureTotal = 0; windowStart = Environment.TickCount64; }
            attempts.TryGetValue(peer, out int failures);
            if (failures >= 5 || failureTotal >= 30) return 429;
            if (!ValidPassword(input) ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(input!)), passwordHash))
            {
                attempts[peer] = failures + 1;
                ++failureTotal; return 401;
            }
            attempts.Remove(peer);
            if (sessions.Count >= 32) sessions.Remove(sessions.MinBy(pair => pair.Value).Key);
            session = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            sessions[session] = DateTimeOffset.UtcNow.AddHours(8);
            return 200;
        }
    }
}
