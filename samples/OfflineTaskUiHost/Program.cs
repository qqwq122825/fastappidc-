using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Node.Ui.Facade;

namespace OfflineTaskUiHost;

internal static class Program
{
    private static readonly Guid HostOwner = Guid.Parse("5f7c1c62-0d2e-4b9a-9d3a-6f0f1f4a2b11");

    [STAThread]
    private static int Main(string[] args)
    {
        var dataRoot = ReadOption(args, "--data") ?? Path.Combine(AppContext.BaseDirectory, "data");
        if (args.Contains("--self-check") || args.Contains("--self-test"))
            return RunSelfCheck(dataRoot, args.Contains("--report"));
        if (args.Contains("--web"))
            return RunWeb(dataRoot, int.TryParse(ReadOption(args, "--port"), out var port) ? port : 0);
        return RunUi(dataRoot);
    }

    private static int RunSelfCheck(string dataRoot, bool writeReport)
    {
        var report = string.Empty;
        var passed = false;
        try
        {
            var task = FacadeSelfCheck.RunAsync(dataRoot);
            task.Wait(TimeSpan.FromMinutes(5));
            (passed, report) = task.Result;
        }
        catch (Exception error)
        {
            report = $"selfcheck_aborted=1 error={error.GetType().Name}: {error.Message}\n";
        }
        Console.Write(report);
        if (writeReport)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "benchmark.txt");
            File.WriteAllText(path, report, new UTF8Encoding(false));
            Console.WriteLine($"report={path}");
        }
        return passed ? 0 : 1;
    }

    private static int RunUi(string dataRoot)
    {
        ApplicationConfiguration.Initialize();
        Directory.CreateDirectory(dataRoot);
        var facade = new TaskFacade(dataRoot);
        var settingsStore = new ProviderSettingsStore(dataRoot);

        using var form = new Form
        {
            Text = "ID 校验",
            StartPosition = FormStartPosition.CenterScreen,
            MinimumSize = new Size(1180, 760),
            Size = new Size(1360, 880)
        };

        var statusBar = BuildStatusBar();
        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(14, 6) };
        var dashboard = new DashboardPanel(facade, settingsStore, HostOwner) { Dock = DockStyle.Fill };
        var mainTab = new TabPage("任务") { Padding = new Padding(0) };
        mainTab.Controls.Add(dashboard);
        tabs.TabPages.Add(mainTab);
        form.Controls.Add(tabs);
        form.Controls.Add(statusBar);

        form.FormClosed += (_, _) =>
        {
            try { facade.DisposeAsync().AsTask().Wait(5000); } catch { }
        };
        Application.Run(form);
        return 0;
    }

    private static Panel BuildStatusBar()
    {
        var assembly = typeof(Program).Assembly;
        var version = assembly.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString() ?? "—";
        var buildDate = assembly.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>()
            .FirstOrDefault(item => item.Key == "BuildDateUtc8")?.Value ?? "—";
        var bar = new Panel { Dock = DockStyle.Top, Height = 36, BackColor = Color.White, Padding = new Padding(14, 0, 14, 0) };
        var text = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(25, 48, 67),
            Text = $"服务运行中 · v{version} · {buildDate} · PID {Environment.ProcessId}"
        };
        var webButton = new Button { Text = "打开网页", Dock = DockStyle.Right, Width = 96, FlatStyle = FlatStyle.System };
        webButton.Enabled = false;
        var settingsButton = new Button { Text = "设置", Dock = DockStyle.Right, Width = 72, FlatStyle = FlatStyle.System };
        settingsButton.Enabled = false;
        bar.Controls.Add(text);
        bar.Controls.Add(webButton);
        bar.Controls.Add(settingsButton);
        return bar;
    }

    private static int RunWeb(string dataRoot, int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Listen(IPAddress.Loopback, port);
        });
        var app = builder.Build();
        var facade = new TaskFacade(dataRoot);
        var store = new ProviderSettingsStore(dataRoot);
        var owner = HostOwner;

        TaskApi.Map(app, facade, _ => owner, StageUploadAsync);
        ProviderWeb.Map(app, store);
        app.MapGet("/", async context =>
        {
            await using var stream = typeof(Program).Assembly.GetManifestResourceStream("OfflineTaskUiHost.app.html");
            if (stream is null) { context.Response.StatusCode = 404; return; }
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            await stream.CopyToAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
        });

        app.Lifetime.ApplicationStarted.Register(() =>
        {
            var url = app.Urls.FirstOrDefault() ?? $"http://127.0.0.1:{port}";
            Console.WriteLine($"READY {{\"url\":\"{url}/\",\"provider\":\"{url}/offline/provider\"}}");
        });
        app.Run();
        return 0;

        async Task<Guid> StageUploadAsync(Guid uploadOwner, Stream body, CancellationToken token)
        {
            var folder = Path.Combine(dataRoot, "uploads");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{Guid.NewGuid():N}.txt");
            await using (var file = File.Create(path))
                await body.CopyToAsync(file, 65536, token).ConfigureAwait(false);
            return facade.RegisterSource(uploadOwner, path);
        }
    }

    private static string? ReadOption(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }
}
