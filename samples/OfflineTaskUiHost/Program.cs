using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Node.Contracts;
using Node.Host;
using Node.Real.Facade;

namespace OfflineTaskUiHost;

internal static class Program
{
    private static readonly Guid HostOwner = Guid.Parse("5f7c1c62-0d2e-4b9a-9d3a-6f0f1f4a2b11");
    private static readonly object WebSync = new();
    private static string? webUrl;
    private static WebApplication? webApp;

    [STAThread]
    private static int Main(string[] args)
    {
        if(args.Contains("--local-ui-check"))
        {
            ApplicationConfiguration.Initialize();
            using var checkForm=new LauncherForm();
            checkForm.PrepareLocalContract();checkForm.Show();Application.DoEvents();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(checkForm.PreviewUiContract()));
            return 0;
        }
        var dataRoot = ReadOption(args, "--data") ?? Path.Combine(AppContext.BaseDirectory, "data");
        if (args.Contains("--web"))
            return RunWeb(dataRoot, int.TryParse(ReadOption(args, "--port"), out var port) ? port : 0);
        return RunUi(dataRoot);
    }

    private static int RunUi(string dataRoot)
    {
        ApplicationConfiguration.Initialize();
        Directory.CreateDirectory(dataRoot);
        var settingsStore = new ProviderSettingsStore(dataRoot);
        MigrateLegacySettings(settingsStore);
        var facade = new RealTaskFacade(dataRoot);
        // 设置直接写文件：不再依赖本机服务是否已启动，关掉窗口也不会丢。
        LauncherForm.LoadTaskSettings = () => TaskView(settingsStore.Load());
        LauncherForm.SaveTaskSettings = posted =>
        {
            var current = settingsStore.Load();
            ApplyTask(posted, current);
            settingsStore.Save(current);
            return settingsStore.FilePath;
        };

        LauncherForm.InProcessRoute = HostRouting.Create(facade, settingsStore, HostOwner);
        LauncherForm.StartLocalService = () => Task.Run(() => EnsureWeb(facade, settingsStore));
        LauncherForm.SaveServiceSettings = (port, password, external) =>
        {
            var current = settingsStore.Load();
            current.ListenPort = Math.Clamp(port, 1024, 65535);
            current.AccessPassword = password;
            current.ExternalHttp = external;
            settingsStore.Save(current);
        };
        LauncherForm.StopLocalService = async () =>
        {
            var app = webApp;
            if (app is null) return;
            await app.StopAsync();
            await app.DisposeAsync();
            webApp = null; webUrl = null;
        };

        LauncherForm.CloseLocalService = async () =>
        {
            if (LauncherForm.StopLocalService is { } stop) await stop();
            await facade.DisposeAsync();
        };
        using var form = new LauncherForm();
        Application.Run(form);
        return 0;
    }

    private static ProxyApiSettings TaskView(ProviderSettings settings) => new()
    {
        SourceUrl = settings.SourceUrl, ProxyKind = ProxyKind.Socks5, Concurrency = settings.Concurrency,
        RetryCount = settings.RetryCount, TimeoutSeconds = settings.TimeoutSeconds, StartRow = settings.StartRow,
        PublicHeadersThroughProxy = settings.PublicHeadersThroughProxy, PublicHeaderReuse = settings.PublicHeaderReuse,
        ProxyMaxUses = 0, DeviceMaxUses = settings.DeviceMaxUses, DeviceCooldownSeconds = settings.DeviceCooldownSeconds,
        SkipAfterAccountSuccess = settings.SkipAfterAccountSuccess, LowIpMode = settings.LowIpMode,
        LowIpPoolTarget = settings.LowIpPoolTarget, DebugMode = settings.DebugMode, ListenPort = settings.ListenPort
    };

    private static void ApplyTask(ProxyApiSettings posted, ProviderSettings target)
    {
        target.SourceUrl = posted.SourceUrl;
        target.Concurrency = posted.Concurrency;
        target.RetryCount = posted.RetryCount;
        target.TimeoutSeconds = posted.TimeoutSeconds;
        target.StartRow = posted.StartRow;
        target.PublicHeadersThroughProxy = posted.PublicHeadersThroughProxy;
        target.PublicHeaderReuse = posted.PublicHeaderReuse;
        target.DeviceMaxUses = posted.DeviceMaxUses;
        target.DeviceCooldownSeconds = posted.DeviceCooldownSeconds;
        target.SkipAfterAccountSuccess = posted.SkipAfterAccountSuccess;
        target.LowIpMode = posted.LowIpMode;
        if (posted.LowIpPoolTarget > 0) target.LowIpPoolTarget = posted.LowIpPoolTarget;
        target.DebugMode = posted.DebugMode;
    }

    /// <summary>设置目录统一为 C:\DataVerifier\settings；旧版 C:\NodeController\settings 首次启动时导入一次。</summary>
    private static void MigrateLegacySettings(ProviderSettingsStore store)
    {
        try
        {
            if (File.Exists(store.FilePath)) return;
            var legacy = new ProxyApiSettingsStore().Load("self");
            if (string.IsNullOrWhiteSpace(legacy.SourceUrl) && legacy.RetryCount == 0 && legacy.PublicHeaderReuse <= 0) return;
            var current = store.Load();
            ApplyTask(legacy, current);
            current.ListenPort = legacy.ListenPort;
            store.Save(current);
        }
        catch { /* 迁移是尽力而为，失败时用默认值继续。 */ }
    }

    private static void MapWebAssets(WebApplication app)
    {
        var assembly = typeof(OfflineTaskUi.TaskWeb).Assembly;
        app.MapGet("/", (HttpContext ctx) =>
        {
            ctx.Response.Headers["Content-Type"] = "text/html; charset=utf-8";
            var html = assembly.GetManifestResourceStream("OfflineTaskUi.index.html")
                ?? throw new InvalidOperationException("index.html 未嵌入。");
            return Results.Stream(html, "text/html; charset=utf-8");
        });
        app.MapGet("/file-io.js", () =>
        {
            var js = assembly.GetManifestResourceStream("OfflineTaskUi.file-io.js")
                ?? throw new InvalidOperationException("file-io.js 未嵌入。");
            return Results.Stream(js, "text/javascript; charset=utf-8");
        });
    }

    private static string EnsureWeb(RealTaskFacade facade, ProviderSettingsStore store)
    {
        lock (WebSync)
        {
            if (webUrl is not null) return webUrl;
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
            builder.Logging.ClearProviders();
            var savedSettings = store.Load();
            var listenPort = Math.Clamp(savedSettings.ListenPort, 1024, 65535);
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.AddServerHeader = false;
                if (savedSettings.ExternalHttp) options.ListenAnyIP(listenPort);
                else options.Listen(IPAddress.Loopback, listenPort);
            });
            var app = builder.Build();
            OfflineTaskUi.TaskWeb.Map(app, facade, ctx => HostEndpoints.Authorized(store, ctx) ? HostOwner : null, (owner, body, token) => StageUploadAsync(facade, owner, body, token));
            ProviderWeb.Map(app, facade, store, HostOwner);
            HostEndpoints.Map(app, facade, store, HostOwner);
            MapWebAssets(app);
            try
            {
                app.StartAsync().GetAwaiter().GetResult();
                webApp = app;
                webUrl = (app.Urls.FirstOrDefault() ?? "").TrimEnd('/');
                return webUrl;
            }
            catch { try { app.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { } return ""; }
        }
    }

    private static async Task<Guid> StageUploadAsync(RealTaskFacade facade, Guid owner, Stream body, CancellationToken token)
    {
        var folder = Path.Combine(facade.DataRoot, "uploads");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{Guid.NewGuid():N}.txt");
        await using (var file = File.Create(path))
            await body.CopyToAsync(file, 65536, token).ConfigureAwait(false);
        return facade.StartLocal(owner, path, true).Id;
    }

    private static int RunWeb(string dataRoot, int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        var effectivePort = port > 0 ? port : Math.Clamp(new ProviderSettingsStore(dataRoot).Load().ListenPort, 1024, 65535);
        builder.WebHost.ConfigureKestrel(options => { options.AddServerHeader = false; options.Listen(IPAddress.Loopback, effectivePort); });
        var app = builder.Build();
        var facade = new RealTaskFacade(dataRoot);
        var store = new ProviderSettingsStore(dataRoot);
        OfflineTaskUi.TaskWeb.Map(app, facade, ctx => HostEndpoints.Authorized(store, ctx) ? HostOwner : null, (owner, body, token) => StageUploadAsync(facade, owner, body, token));
        ProviderWeb.Map(app, facade, store, HostOwner);
        HostEndpoints.Map(app, facade, store, HostOwner);
        MapWebAssets(app);
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            var url = app.Urls.FirstOrDefault() ?? $"http://127.0.0.1:{port}";
            Console.WriteLine($"READY {{\"url\":\"{url}/\"}}");
        });
        app.Run();
        return 0;
    }

    private static string? ReadOption(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
