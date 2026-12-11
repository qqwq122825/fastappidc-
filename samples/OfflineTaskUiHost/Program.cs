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
        // 公共头服务器（anisette）允许在设置里指定，启动时生效，避免依赖公共共享服务。
        var startupSettings = settingsStore.Load();
        if (!string.IsNullOrWhiteSpace(startupSettings.AnisetteOrigins))
            Environment.SetEnvironmentVariable("NODE_ANISETTE_ORIGINS", startupSettings.AnisetteOrigins);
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

    private static Panel BuildStatusBar(ProviderSettingsStore store, Action openWeb, Action openSettings, Action clearData, Action showHistory)
    {
        var assembly = typeof(Program).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "-";
        var buildDate = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(item => item.Key == "BuildDateUtc8")?.Value ?? "-";
        var shortVersion = version.Split('+')[0];
        var revision = version.Contains('+') ? version[(version.IndexOf('+') + 1)..] : "";
        if (revision.Length > 7) revision = revision[..7];

        var bar = new Panel { Dock = DockStyle.Top, Height = 38, BackColor = Color.White, Padding = new Padding(14, 0, 14, 0) };
        var port = Math.Clamp(store.Load().ListenPort, 1024, 65535);
        var text = new Label
        {
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.FromArgb(74, 96, 114),
            Text = $"服务运行中 · v{shortVersion}{(revision.Length > 0 ? " · " + revision : "")} · {buildDate} · http://127.0.0.1:{port} · PID {Environment.ProcessId} · 仅本机"
        };
        var history = new Button { Text = "历史任务", Dock = DockStyle.Right, Width = 92, FlatStyle = FlatStyle.System };
        history.Click += (_, _) => showHistory();
        var clear = new Button { Text = "清理数据", Dock = DockStyle.Right, Width = 92, FlatStyle = FlatStyle.System };
        clear.ForeColor = Color.FromArgb(180, 35, 24);
        clear.Click += (_, _) => clearData();
        var web = new Button { Text = "打开网页", Dock = DockStyle.Right, Width = 96, FlatStyle = FlatStyle.System };
        web.Click += (_, _) => openWeb();
        var settings = new Button { Text = "设置", Dock = DockStyle.Right, Width = 72, FlatStyle = FlatStyle.System };
        settings.Click += (_, _) => openSettings();
        bar.Controls.Add(text);
        bar.Controls.Add(history);
        bar.Controls.Add(clear);
        bar.Controls.Add(web);
        bar.Controls.Add(settings);
        return bar;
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

    /// <summary>老版本把设置写在 C:\NodeController\settings；首次启动时导入，避免升级后配置看起来丢失。</summary>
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

    private static void ClearData(string dataRoot)
    {
        try
        {
            foreach (var name in new[] { "tasks", "file-cache" })
            {
                var path = Path.Combine(dataRoot, name);
                if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            }
            var history = Path.Combine(dataRoot, "history.sqlite");
            if (File.Exists(history)) File.Delete(history);
            MessageBox.Show($"已清理数据目录：{dataRoot}\n历史任务与缓存已删除，外部 TXT 和代理设置保留。", "清理数据", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "清理失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static void ShowSettings(ProviderSettingsStore store, string dataRoot)
    {
        var current = store.Load();
        using var dialog = new Form
        {
            Text = "设置", StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(470, 320), ShowInTaskbar = false
        };
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 2, RowCount = 5 };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 125));
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var enableHttp = new CheckBox { Text = "允许外部 HTTP 访问", Checked = current.ExternalHttp, AutoSize = true };
        var port = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = Math.Clamp(current.ListenPort, 1024, 65535), Width = 120 };
        var password = new TextBox { Text = current.AccessPassword, UseSystemPasswordChar = true, Dock = DockStyle.Fill };
        void Field(int row, string text, Control control)
        {
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            content.Controls.Add(new Label { Text = text, AutoSize = true, Margin = new Padding(0, 8, 8, 0) }, 0, row);
            control.Margin = new Padding(0, 8, 0, 0);
            content.Controls.Add(control, 1, row);
        }
        content.Controls.Add(enableHttp, 0, 0);
        content.SetColumnSpan(enableHttp, 2);
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Field(1, "服务端口（内外共用）", port);
        Field(2, "访问密码", password);
        var note = new Label
        {
            AutoSize = true, MaximumSize = new Size(420, 0), ForeColor = Color.DimGray, Margin = new Padding(0, 18, 0, 0),
            Text = "本地和外部共用上述端口；关闭外部仅监听127.0.0.1。外部 HTTP 不加密，仅适合可信网络；本程序不会开放防火墙。应用后重启网页服务，终止当前任务。"
        };
        content.Controls.Add(note, 0, 3);
        content.SetColumnSpan(note, 2);
        content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var footer = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(18, 0, 18, 14) };
        var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        var apply = new Button { Text = "应用并重启服务", AutoSize = true, DialogResult = DialogResult.OK };
        footer.Controls.Add(apply);
        footer.Controls.Add(cancel);
        dialog.Controls.Add(content);
        dialog.Controls.Add(footer);
        dialog.AcceptButton = apply;
        dialog.CancelButton = cancel;
        if (dialog.ShowDialog() == DialogResult.OK)
        {
            try
            {
                if (enableHttp.Checked && string.IsNullOrEmpty(password.Text))
                {
                    MessageBox.Show(dialog, "允许外部 HTTP 访问时必须设置访问密码。", "设置未保存", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                current.ListenPort = (int)port.Value;
                current.AccessPassword = password.Text;
                current.ExternalHttp = enableHttp.Checked;
                store.Save(current);
            }
            catch (Exception error) { MessageBox.Show(dialog, error.Message, "设置未保存", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }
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
