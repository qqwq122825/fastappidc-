using Node.Contracts;
using Node.Contracts.Ui;
using Node.Engine;
using Node.Engine.Verification;

namespace RealTaskUi;

/// <summary>
/// 真实任务会话：与离线壳的 <c>Simulation</c> 暴露同一组可观察字段（阶段、总数、完成数、在途、准备中、峰值、分类计数），
/// 但内部驱动的是真实引擎（有序提交、设备池、代理/网关路由）。
/// 壳的界面与 SQLite 层不需要改动，把 <c>Simulation</c> 换成 <see cref="RealSession"/> 即可。
/// </summary>
public sealed class RealSession : IDisposable
{
    private readonly DataFileWorkspace workspace;
    private readonly string owner = Guid.NewGuid().ToString("N");
    private string taskId = "";
    private string directory;

    public RealSession(string dataRoot, IDeviceRegistrar registrar, IAccountVerifier verifier)
    {
        directory = dataRoot;
        workspace = new DataFileWorkspace(dataRoot, registrar, verifier);
    }

    /// <summary>与壳一致：先登记输入（扫描行号），再启动。</summary>
    public RealRunState Start(string txtPath, int concurrency, long startRow = 0, int retries = 1)
    {
        var ready = workspace.StartLocal(owner, txtPath, true);
        taskId = ready.Id;
        var state = workspace.StartSimulation(owner, taskId, new FileSimulationRequest
        {
            Concurrency = concurrency,
            StartRow = startRow,
            ProxyRetryCount = retries,
            DelayMs = 0,
            ValidateRowFormat = false,
            RowDeadlineSeconds = 60,
            DeferredTimeoutLimit = 0
        });
        // StartSimulation 可能返回新的任务 id：后续轮询/分页必须用它的 id，不能用登记时的 id。
        taskId = state.Id;
        return Map(state);
    }

    public RealRunState Poll() => taskId.Length == 0 ? new RealRunState("", "待开始", 0, 0, new Dictionary<string, int>()) : Map(workspace.Get(owner, taskId));

    /// <summary>分类分页：与壳的 ResultRepository 同样的"只读已提交"语义。</summary>
    public DataFilePage Rows(string category, int page, int size)
        => taskId.Length == 0 ? new DataFilePage { Total = 0 } : workspace.PageCommitted(owner, taskId, category, page, size);

    public RealRunState Pause(bool paused)
        => Map(workspace.Pause(owner, taskId, paused));

    public RealRunState Stop()
        => Map(workspace.Cancel(owner, taskId));

    private static RealRunState Map(DataFileView view)
    {
        var phase = view.State switch
        {
            "Running" when view.Paused => "已暂停",
            "Running" when view.Stopping => "停止中",
            "Running" => "运行中",
            "Interrupted" => "中断",
            _ => "已完成"
        };
        var counts = (view.Counts ?? new Dictionary<string, long>())
            .Where(p => p.Value > 0)
            .ToDictionary(p => p.Key, p => (int)p.Value, StringComparer.Ordinal);
        return new RealRunState(view.Id, phase, view.TotalRows, view.RowsCommitted, counts)
        {
            Concurrency = view.Concurrency,
            InFlight = view.InFlight,
            Preparing = view.DeviceRegistering,
            PeakInFlight = view.PeakInFlight,
            RowsPerSecond = view.RowsPerSecond,
            Error = view.Error ?? ""
        };
    }

    public void Dispose() => workspace.Dispose();
}

/// <summary>与壳的 RunState 同名的可观察合同（字段一一对应，界面按名读取）。</summary>
public sealed record RealRunState(string Id, string Phase, long Total, long Done, IReadOnlyDictionary<string, int> Counts)
{
    public bool Active => Phase is "运行中" or "已暂停" or "停止中";
    public int Concurrency { get; init; }
    public int InFlight { get; init; }
    public int Preparing { get; init; }
    public int PeakInFlight { get; init; }
    public double RowsPerSecond { get; init; }
    public string Error { get; init; } = "";
}
