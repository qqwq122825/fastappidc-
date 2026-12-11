using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Node.Contracts;
using Node.Contracts.Ui;
using Node.Probes;
using Node.Real.Facade;

namespace OfflineTaskUiHost;

/// <summary>桌面进程内路由：把 LauncherForm 的 ApiAsync 路径直接映射到 facade，不走 HTTP。</summary>
internal static class HostRouting
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly object Sync = new();
    private static readonly Dictionary<string, LocalFileOpenView> LocalOpens = [];
    private static Guid? currentId;
    /// <summary>桌面与网页共享的当前任务指针。</summary>
    internal static Guid? CurrentId
    {
        get { lock (Sync) return currentId; }
        set { lock (Sync) currentId = value; }
    }

    internal static Func<string, HttpMethod, object?, CancellationToken, Task<object?>> Create(RealTaskFacade facade, ProviderSettingsStore store, Guid owner, ILocalTaskService? local = null)
        => (path, method, body, token) => Route(facade, local ?? facade.Local, store, owner, path, method, body, token);

    private static T BodyAs<T>(object? body)
    {
        if (body is T typed) return typed;
        if (body is null) return default!;
        return JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(body, Json), Json)!;
    }

    private static async Task<object?> Route(RealTaskFacade facade, ILocalTaskService local, ProviderSettingsStore store, Guid owner,
        string path, HttpMethod method, object? body, CancellationToken token)
    {
        var uri = new Uri("http://local" + path);
        var route = uri.AbsolutePath;
        var query = ParseQuery(uri.Query);
        string Q(string name) => query.TryGetValue(name, out var v) ? v : "";

        if (route == "/files/current")
        {
            Guid? selected;lock(Sync)selected=currentId;
            if(selected is not Guid id)return null;
            return await Task.Run(()=>facade.ViewOf(owner,id),token).ConfigureAwait(false);
        }

        if (route.StartsWith("/files/") && route.EndsWith("/rows"))
        {
            if (method != HttpMethod.Get) throw new InvalidOperationException("读取结果需要 GET。");
            var id = Guid.Parse(route.Split('/')[2]);
            var category = Q("category") is { Length: > 0 } c ? c : "all";
            if (category == "0") category = "all";
            var page = int.TryParse(Q("page"), out var pv) ? Math.Max(1, pv) : 1;
            var size = int.TryParse(Q("size"), out var sv) ? Math.Clamp(sv, 1, 100) : 100;
            // SQLite reads must not run on the desktop synchronization context.
            return await local.RowsAsync(owner, id, new(category, page, size, Q("query"), Q("preview")=="true"), token).ConfigureAwait(false);
        }

        if (route.StartsWith("/files/") && (route.EndsWith("/simulate") || route.EndsWith("/repeat")))
        {
            var id = Guid.Parse(route.Split('/')[2]);
            var options = method == HttpMethod.Post && body is not null ? BodyAs<SimulationOptions>(body) : new SimulationOptions();
            var view = await Task.Run(() => facade.StartSimulationNative(owner, id, options), token).ConfigureAwait(false);
            lock (Sync) currentId = Guid.Parse(view.Id);
            return view;
        }

        if (route.StartsWith("/files/") && route.EndsWith("/resume"))
        {
            var id = Guid.Parse(route.Split('/')[2]);
            facade.Pause(owner, id, false);
            return facade.ViewOf(owner, id);
        }

        if (route.StartsWith("/files/") && route.EndsWith("/pause"))
        {
            var id = Guid.Parse(route.Split('/')[2]);
            var paused = true;
            if (body is not null)
            {
                try
                {
                    using var doc = JsonDocument.Parse(JsonSerializer.Serialize(body, Json));
                    paused = !(doc.RootElement.TryGetProperty("paused", out var p) && p.ValueKind == JsonValueKind.False);
                }
                catch (JsonException) { }
            }
            facade.Pause(owner, id, paused);
            return facade.ViewOf(owner, id);
        }

        if (route.StartsWith("/files/") && route.EndsWith("/cancel"))
        {
            var id = Guid.Parse(route.Split('/')[2]);
            facade.Cancel(owner, id);
            return facade.ViewOf(owner, id);
        }

        if (route.StartsWith("/files/") && route.EndsWith("/exports"))
        {
            if (method != HttpMethod.Post) throw new InvalidOperationException("创建导出需要 POST。");
            var id = Guid.Parse(route.Split('/')[2]);
            var category = Q("category") is { Length: > 0 } cc ? cc : "all";
            var format = Q("format") is { Length: > 0 } f ? f : "accountPasswordBundle";
            return await local.StartExportAsync(owner, id, new(category, format), token).ConfigureAwait(false);
        }

        if (route.StartsWith("/file-exports/") && route.EndsWith("/cancel"))
        {
            if (method != HttpMethod.Post) throw new InvalidOperationException("取消导出需要 POST。");
            var id = route.Split('/')[2];
            return await local.CancelExportAsync(owner, id, token).ConfigureAwait(false);
        }

        if (route.StartsWith("/file-exports/") && route.EndsWith("/download-ticket"))
        {
            var id = route.Split('/')[2];
            await local.DownloadAsync(owner, id, token).ConfigureAwait(false);
            return new { url = $"/file-exports/{id}/download" };
        }

        if (route.StartsWith("/file-exports/"))
        {
            var id = route.Split('/')[2];
            return await local.ExportAsync(owner, id, token).ConfigureAwait(false);
        }

        if (route == "/proxy-api/settings")
        {
            if (method == HttpMethod.Get)
            {
                var s = store.Load();
                return new
                {
                    listenPort = s.ListenPort, startRow = (long)s.StartRow,
                    publicHeadersThroughProxy = s.PublicHeadersThroughProxy, publicHeaderReuse = s.PublicHeaderReuse,
                    proxyMaxUses = 0, deviceMaxUses = s.DeviceMaxUses, deviceCooldownSeconds = s.DeviceCooldownSeconds,
                    skipAfterAccountSuccess = s.SkipAfterAccountSuccess, lowIpMode = s.LowIpMode, lowIpPoolTarget = s.LowIpPoolTarget, gatewayEndpoint = s.GatewayEndpoint, debugMode = s.DebugMode,
                    sourceUrl = s.SourceUrl, proxyKind = 2, concurrency = s.Concurrency,
                    retryCount = s.RetryCount, timeoutSeconds = s.TimeoutSeconds
                };
            }
            var posted = BodyAs<ProxyApiSettings>(body);
            var current = store.Load();
            current.SourceUrl = posted.SourceUrl;
            current.Concurrency = posted.Concurrency;
            current.RetryCount = posted.RetryCount;
            current.TimeoutSeconds = posted.TimeoutSeconds;
            current.StartRow = posted.StartRow;
            current.PublicHeaderReuse = posted.PublicHeaderReuse;
            current.DeviceMaxUses = posted.DeviceMaxUses;
            current.DeviceCooldownSeconds = posted.DeviceCooldownSeconds;
            current.LowIpMode = posted.LowIpMode;
            current.LowIpPoolTarget = posted.LowIpPoolTarget;
            current.GatewayEndpoint = (posted.GatewayEndpoint ?? "").Trim();
            current.PublicHeadersThroughProxy = posted.PublicHeadersThroughProxy;
            current.SkipAfterAccountSuccess = posted.SkipAfterAccountSuccess;
            current.DebugMode = posted.DebugMode;
            store.Save(current);
            return new { saved = true };
        }

        if (route == "/proxy-api/connectivity")
        {
            var settings = body is not null ? BodyAs<ProxyApiSettings>(body) : null;
            settings ??= new ProxyApiSettings { SourceUrl = store.Load().SourceUrl, TimeoutSeconds = store.Load().TimeoutSeconds };
            var service = new ProxyConnectivityService();
            return await Task.Run(() => service.TestAsync(settings, token), token).ConfigureAwait(false);
        }

        if (route == "/local-file-open" && method == HttpMethod.Post)
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(body, Json));
            var filePath = doc.RootElement.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
            if (filePath.Length == 0) throw new InvalidOperationException("缺少文件路径。");
            var handle = await Task.Run(() => facade.StartLocal(owner, filePath, true), token).ConfigureAwait(false);
            var data = facade.ViewOf(owner, handle.Id);
            var opening = new LocalFileOpenView
            {
                Ticket = handle.Id.ToString("N"), State = "Completed", Name = data.Name,
                BytesProcessed = data.TotalBytes, TotalBytes = data.TotalBytes,
                Encoding = data.HeaderEncoding, Message = "文件已登记。", Result = data
            };
            lock (Sync) { LocalOpens[opening.Ticket] = opening; currentId = handle.Id; }
            return opening;
        }

        if (route.StartsWith("/local-file-open/"))
        {
            var ticket = route.Split('/')[2];
            lock (Sync) return LocalOpens.TryGetValue(ticket, out var opening) ? opening : null;
        }

        if (route == "/files/clear")
        {
            if (method != HttpMethod.Post) throw new InvalidOperationException("清理数据需要 POST。");
            await local.ClearAsync(token).ConfigureAwait(false);
            lock (Sync) { LocalOpens.Clear(); currentId = null; }
            return new { cleared = true };
        }

        if (route == "/files/history")
        {
            return await local.HistoryAsync(owner, token).ConfigureAwait(false);
        }

        // 历史窗口：删除单条历史记录（界面上的"删除"按钮）。
        if (route.StartsWith("/files/history/") && route.EndsWith("/delete", StringComparison.Ordinal) && method == HttpMethod.Post)
        {
            var segments = route.Split('/');
            if (segments.Length != 5) throw new InvalidOperationException("历史删除路径无效：" + path);
            return await Task.Run(() => facade.DeleteHistory(owner, segments[3]), token).ConfigureAwait(false);
        }

        // 历史窗口：按任务 id 打开只读视图。只查不改，主任务运行中也能看
        // （SelectHistory 会切换当前任务并在忙碌时拒绝，那是"切换"专用）。
        if (method == HttpMethod.Get && route.StartsWith("/files/") && route.Split('/').Length == 3)
        {
            var segments = route.Split('/');
            return await Task.Run(() => facade.ViewOf(owner, Guid.Parse(segments[2])), token).ConfigureAwait(false);
        }

        // 主窗口：从历史切到某个任务查看（会切换 current，忙碌时按设计拒绝）。
        if (route.StartsWith("/files/history/") && route.EndsWith("/select", StringComparison.Ordinal) && method == HttpMethod.Post)
        {
            var segments = route.Split('/');
            if (segments.Length != 5) throw new InvalidOperationException("历史切换路径无效：" + path);
            return await Task.Run(() => facade.SelectHistory(owner, segments[3]), token).ConfigureAwait(false);
        }

        if (route == "/activity")
        {
            Guid? selected;lock(Sync)selected=currentId;
            if(selected is not Guid id)return new {fileBusy=false,cpuBusy=false};
            var view=await Task.Run(()=>facade.ViewOf(owner,id),token).ConfigureAwait(false);
            return new {fileBusy=view.State=="Running",cpuBusy=false,state=view.State,rowsCommitted=view.RowsCommitted,rowsFinished=view.RowsFinished};
        }

        throw new InvalidOperationException("未映射的进程内路由：" + path);
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query)
            .ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
    }
}
