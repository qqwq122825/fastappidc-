using System.Windows.Forms;
using System.Text;
using Node.Engine;

namespace Node.Host;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Install owner-loss protection BEFORE settings, recovery, networking or engine startup.
        if(args.Contains("--serve",StringComparer.Ordinal))
        {
            try{BackendOwnerWatchdog.StartFromEnvironment();}
            catch(Exception error)when(error is not (OutOfMemoryException or AccessViolationException))
            {Console.Error.WriteLine("START_FAILED: "+error.GetType().Name+": launcher ownership unavailable");Environment.ExitCode=1;return;}
        }
        var recoveryAt=Array.IndexOf(args,"--recovery-export-task");if(recoveryAt<0)recoveryAt=Array.IndexOf(args,"--export-db");
        AppDomain.CurrentDomain.ProcessExit+=(_,_)=>RunLog.FlushAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
        RunLog.Initialize(recoveryAt>=0?"recovery-export":args.Contains("--serve",StringComparer.Ordinal)?"backend":"launcher");
        AppDomain.CurrentDomain.UnhandledException+=(_,e)=>RunLog.Error("runtime","unhandled",e.ExceptionObject as Exception??new Exception("non-exception"),$"terminating={e.IsTerminating}");
        TaskScheduler.UnobservedTaskException+=(_,e)=>{RunLog.Error("runtime","unobserved-task",e.Exception);e.SetObserved();};
        Application.ThreadException+=(_,e)=>RunLog.Error("ui","thread-exception",e.Exception);
        try{RecoveryBatch.Ensure();}catch(Exception error){RunLog.Error("recovery","batch-create-failed",error);}
        if(recoveryAt>=0)
        {
            var data=RecoveryBatch.DataRoot();var resultFile=Path.Combine(data,"recovery-export-result.txt");
            try
            {
                if(recoveryAt+1>=args.Length)throw new ArgumentException("缺少任务目录。");
                using var recoveryMutex=new Mutex(true,"Local\\NodeController.Launcher",out var ownsLauncherMutex);
                if(!ownsLauncherMutex)throw new InvalidOperationException("NodeController.exe 仍在运行；请先关闭程序再执行恢复导出。");
                var result=CrashRecoveryExporter.ExportTaskAsync(data,args[recoveryAt+1]).GetAwaiter().GetResult();
                var text=$"导出成功\r\nZIP={result.ZipPath}\r\nROWS={result.Rows:N0}\r\n";File.WriteAllText(resultFile,text,new UTF8Encoding(true));
                RunLog.Info("recovery","export-completed",$"rows={result.Rows} categories={result.Categories.Count}");Environment.ExitCode=0;
            }
            catch(Exception error)
            {
                Directory.CreateDirectory(data);File.WriteAllText(resultFile,$"导出失败：{error.GetType().Name}：{error.Message}\r\n",new UTF8Encoding(true));
                RunLog.Error("recovery","export-failed",error);Environment.ExitCode=5;
            }
            return;
        }
        var listAt=Array.IndexOf(args,"--list-tasks");
        if(listAt>=0)
        {
            // Command-line inventory: no window, no HTTP, no in-app history needed.
            var data=listAt+1<args.Length&&!args[listAt+1].StartsWith("--",StringComparison.Ordinal)?Path.GetFullPath(args[listAt+1]):RecoveryBatch.DataRoot();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(Node.Engine.TaskDatabaseInspector.List(data)));return;
        }
        if(args.Contains("--settings-contract",StringComparer.Ordinal))
        {Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(SettingsContract.Run()));return;}
        if(args.Contains("--update-contract",StringComparer.Ordinal))
        {Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(SoftwareUpdateContract.Run()));return;}
        if(args.Contains("--version",StringComparer.Ordinal))
        {Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new Node.Contracts.HealthInfo()));return;}
        if (args.Contains("--serve", StringComparer.Ordinal))
        {
            try { Backend.RunAsync(args).GetAwaiter().GetResult(); }
            catch (Exception error)
            {
                RunLog.Error("backend","start-failed",error);
                // Never echo raw command line, environment variables or credentials.
                Console.Error.WriteLine($"START_FAILED: {error.GetType().Name}: {error.Message}");
                Environment.ExitCode = 1;
            }
            return;
        }
        if(args.Contains("--request-stage-contract",StringComparer.Ordinal)){Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(RequestStagePreview.RunAsync().GetAwaiter().GetResult()));return;}
        ApplicationConfiguration.Initialize();
        if(args.Contains("--export-category-contract",StringComparer.Ordinal))
        {Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(LauncherForm.ExportCategoryUiContract()));return;}
        if(args.Contains("--preview-ui-contract",StringComparer.Ordinal))
        {using var form=new LauncherForm();Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(form.PreviewUiContract()));return;}
        if(args.Contains("--device-ui-contract",StringComparer.Ordinal))
        {
            using var form=new LauncherForm();Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(form.DeviceUiContract(args.Contains("--screenshot",StringComparer.Ordinal)?args[Array.IndexOf(args,"--screenshot")+1]:null)));return;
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
        RunLog.Info("process","exit");
    }
}
