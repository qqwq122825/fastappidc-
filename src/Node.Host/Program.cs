using System.Windows.Forms;

namespace Node.Host;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if(args.Contains("--settings-contract",StringComparer.Ordinal))
        {Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(SettingsContract.Run()));return;}
        if(args.Contains("--version",StringComparer.Ordinal))
        {Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new Node.Contracts.HealthInfo()));return;}
        if (args.Contains("--serve", StringComparer.Ordinal))
        {
            try { Backend.RunAsync(args).GetAwaiter().GetResult(); }
            catch (Exception error)
            {
                // Never echo raw command line, environment variables or credentials.
                Console.Error.WriteLine($"START_FAILED: {error.GetType().Name}: {error.Message}");
                Environment.ExitCode = 1;
            }
            return;
        }
        if(args.Contains("--request-stage-contract",StringComparer.Ordinal)){Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(RequestStagePreview.RunAsync().GetAwaiter().GetResult()));return;}
        ApplicationConfiguration.Initialize();
        if(args.Contains("--preview-ui-contract",StringComparer.Ordinal))
        {using var form=new LauncherForm();Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(form.PreviewUiContract()));return;}
        if(args.Contains("--device-ui-contract",StringComparer.Ordinal))
        {
            using var form=new LauncherForm();Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(form.DeviceUiContract(args.Contains("--screenshot",StringComparer.Ordinal)?args[Array.IndexOf(args,"--screenshot")+1]:null)));return;
        }
        if(args.Contains("--history-ui-contract",StringComparer.Ordinal))
        {
            using var form=new LauncherForm();Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(form.HistoryUiContract(args.Contains("--screenshot",StringComparer.Ordinal)?args[Array.IndexOf(args,"--screenshot")+1]:null)));return;
        }
        if(args.Contains("--speed-file-contract",StringComparer.Ordinal))
        {
            var at=Array.IndexOf(args,"--input");if(at<0||at+1>=args.Length){Environment.ExitCode=2;return;}
            using var form=new LauncherForm();Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(form.SpeedFileContract(args[at+1])));return;
        }
        if (args.Contains("--data-task-contract", StringComparer.Ordinal))
        {
            using var form = new LauncherForm(); Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(form.DataTaskContract())); return;
        }
        if (args.Contains("--layout-contract", StringComparer.Ordinal))
        {
            using var form = new LauncherForm(); Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(form.LayoutContract())); return;
        }
        if(args.Contains("--proxy-connectivity-ui-contract",StringComparer.Ordinal))
        {
            var at=Array.IndexOf(args,"--screenshot");using var form=new LauncherForm();Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(form.ProxyConnectivityUiContract(at>=0&&at+1<args.Length?args[at+1]:null)));return;
        }
        if(args.Contains("--device-pool-ui-contract",StringComparer.Ordinal))
        {
            var data=Environment.GetEnvironmentVariable("NODE_DATA_DIR")??System.IO.Path.Combine(AppContext.BaseDirectory,"data");
            var settings=Node.Engine.Apple.AppleVerificationSettings.FromEnvironment(data);
            var registrar=new Node.Engine.Apple.AppleDeviceRegistrar(new Node.Engine.Apple.AppleAnisetteClient(settings));var inventory=registrar.Inventory();
            var at=Array.IndexOf(args,"--screenshot");var concurrencyAt=Array.IndexOf(args,"--concurrency");var count=concurrencyAt>=0&&concurrencyAt+1<args.Length&&int.TryParse(args[concurrencyAt+1],out var parsed)?parsed:20;using var form=new LauncherForm();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(form.DevicePoolUiContract(new(){TotalDevices=inventory.Provisioned,IdleDevices=inventory.Provisioned,IncompleteDevices=inventory.Incomplete},at>=0&&at+1<args.Length?args[at+1]:null,count)));return;
        }
        using var instance = new Mutex(true, "Local\\NodeController.Launcher", out var firstInstance);
        if (!firstInstance)
        {
            MessageBox.Show("启动器已在运行。更新版本时，请先保存并关闭旧窗口，再运行当前版本，避免另起一套任务引擎。", "节点计算服务");
            return;
        }
        Application.Run(new LauncherForm());
    }
}
