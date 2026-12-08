using System.Collections.Immutable;
using Node.Contracts;
using Node.Contracts.Ui;
using Node.Engine;
using Node.Engine.Apple;
using Node.Probes;

namespace Node.Real.Facade;

/// <summary>
/// <see cref="ITaskFacade"/> 的真实实现：把 OP 契约委托给 main 的真实引擎
/// （DataFileWorkspace + Apple 设备注册 / GSA 校验 / Anisette 公共头）。
/// owner 使用 Guid 的十六进制字符串映射；任务句柄对应引擎内部的 guid 字符串 id。
/// </summary>
public sealed class RealTaskFacade : ITaskFacade, IAsyncDisposable
{
    private static readonly Dictionary<ResultCategory, string> CategoryToEngine = new()
    {
        [ResultCategory.Correct] = "PasswordCorrect",
        [ResultCategory.Incorrect] = "PasswordIncorrect",
        [ResultCategory.Inactive] = "NotActivated",
        [ResultCategory.Locked] = "Locked",
        [ResultCategory.TwoFactor] = "TwoFactor",
        [ResultCategory.Missing] = "NotExists",
        [ResultCategory.TimedOut] = "Timeout",
        [ResultCategory.Other] = "Other",
        [ResultCategory.Parsed] = "Parsed",
        [ResultCategory.Empty] = "Empty",
        [ResultCategory.InvalidUtf8] = "InvalidUtf8",
        [ResultCategory.TooLong] = "TooLong",
        [ResultCategory.Skipped] = "Skipped",
    };

    private static readonly Dictionary<string, ResultCategory> EngineToCategory =
        CategoryToEngine.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);

    private readonly DataFileWorkspace workspace;
    private readonly string dataRoot;
    private readonly ProviderSettingsStore store;
    private readonly Dictionary<string, ProxyPoolService> pools = [];
    private readonly object poolSync = new();
    private readonly CancellationTokenSource stopping = new();

    public RealTaskFacade(string dataRoot)
    {
        this.dataRoot = Path.GetFullPath(dataRoot);
        Directory.CreateDirectory(this.dataRoot);
        // main 的真实 Apple 工作区：设备注册 + GSA 校验 + Anisette 公共头。
        var apple = AppleVerificationSettings.FromEnvironment(this.dataRoot);
        var anisette = new AppleAnisetteClient(apple);
        workspace = new DataFileWorkspace(this.dataRoot,
            new AppleDeviceRegistrar(anisette),
            new AppleGsaVerifier(apple, anisette));
        store = new ProviderSettingsStore(this.dataRoot);
    }

    public string DataRoot => dataRoot;

    private static string Key(Guid owner) => owner.ToString("N");
    private static TaskHandle Handle(DataFileView view) => new(Guid.Parse(view.Id));

    public TaskHandle StartLocal(Guid owner, string path, bool prepareOnly)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("缺少文件路径。", nameof(path));
        var view = workspace.StartLocal(Key(owner), Path.GetFullPath(path), prepareOnly);
        return Handle(view);
    }

    public TaskHandle StartSimulation(Guid owner, Guid sourceId, SimulationOptions options)
    {
        var key = Key(owner);
        var settings = store.Load();
        if (string.IsNullOrWhiteSpace(settings.SourceUrl)) throw new InvalidOperationException("请先保存代理 API。");
        var pool = GetPool(key);

        // 提取 1 个节点即可通过引擎校验；引擎随后按缺口后台补到目标（低IP 200 / 多IP并发数）。
        var first = Extract(pool, settings, 1);
        var view = workspace.StartSimulation(key, sourceId.ToString("N"),
            ToFileRequest(options, settings), first,
            (requested, token) => RefillAsync(pool, settings, requested, token));
        return Handle(view);
    }

    public Snapshot Pause(Guid owner, Guid id, bool paused)
    {
        var view = workspace.Pause(Key(owner), id.ToString("N"), paused);
        return SnapshotOf(view);
    }

    public Snapshot Cancel(Guid owner, Guid id)
    {
        var view = workspace.Cancel(Key(owner), id.ToString("N"));
        return SnapshotOf(view);
    }

    public Task<PagedRows> PageAsync(Guid owner, Guid id, ResultCategory category, int page, int size,
        CancellationToken ct = default)
    {
        var engineCategory = category == ResultCategory.All ? "all" : CategoryToEngine[category];
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            // OP 契约页码 0 起，引擎页码 1 起。
            var dataPage = workspace.Page(Key(owner), id.ToString("N"), engineCategory, page + 1, size);
            var rows = dataPage.Rows.Select(RowOf).ToImmutableArray();
            return new PagedRows(page, size, dataPage.Total, rows);
        }, ct);
    }

    public Task<long> ExportAsync(Guid owner, Guid id, ResultCategory category, Stream stream,
        CancellationToken ct, IProgress<long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var engineCategory = category == ResultCategory.All ? "all" : CategoryToEngine[category];
        return workspace.ExportAsync(Key(owner), id.ToString("N"), engineCategory, stream, ct,
            progress is null ? null : (done, _) => progress.Report(done));
    }

    public Snapshot Snapshot(Guid owner, Guid id)
    {
        var view = workspace.Get(Key(owner), id.ToString("N"));
        return SnapshotOf(view);
    }

    /// <summary>八类验证计数（契约外读扩展，供进度面板显示）。</summary>
    public long[] Counts(Guid owner, Guid id)
    {
        var view = workspace.Get(Key(owner), id.ToString("N"));
        var counts = new long[8];
        var map = view.Counts ?? new Dictionary<string, long>();
        var order = new[] { "PasswordCorrect", "PasswordIncorrect", "NotActivated", "Locked",
            "TwoFactor", "NotExists", "Timeout", "Other" };
        for (var i = 0; i < order.Length; i++)
            if (map.TryGetValue(order[i], out var value)) counts[i] = value;
        return counts;
    }

    /// <summary>提取 1 个节点验证接口连通（供网页测试代理）。</summary>
    public async Task<List<string>> ExtractForProbeAsync(string sourceUrl, CancellationToken token)
    {
        using var pool = new ProxyPoolService();
        var batch = await pool.ImportAsync(new ProxyPoolImportRequest
        {
            SourceUrl = sourceUrl,
            ProxyKind = ProxyKind.Socks5,
            ReplaceExisting = true,
            WorkConcurrency = 1
        }, token).ConfigureAwait(false);
        if (batch.Outcome != "Imported" || batch.LatestNodes.Count == 0)
            throw new InvalidOperationException(batch.Message + (batch.RequiredIp.Length > 0 ? " 白名单IP：" + batch.RequiredIp : ""));
        return batch.LatestNodes.Select(node => node.Address).ToList();
    }

    private ProxyPoolService GetPool(string owner)
    {
        lock (poolSync)
        {
            if (!pools.TryGetValue(owner, out var pool)) { pool = new ProxyPoolService(); pools[owner] = pool; }
            return pool;
        }
    }

    private IReadOnlyList<ProxyPoolNode> Extract(ProxyPoolService pool, ProviderSettings settings, int count)
    {
        var request = new ProxyPoolImportRequest
        {
            SourceUrl = settings.SourceUrl,
            ProxyKind = ProxyKind.Socks5,
            ReplaceExisting = true,
            WorkConcurrency = settings.Concurrency
        };
        var batch = pool.ImportAsync(request, stopping.Token).GetAwaiter().GetResult();
        if (batch.Outcome != "Imported" || batch.LatestNodes.Count == 0)
            throw new InvalidOperationException(batch.Message + (batch.RequiredIp.Length > 0 ? " 白名单IP：" + batch.RequiredIp : ""));
        return batch.LatestNodes.Take(count).ToArray();
    }

    private async Task<IReadOnlyList<ProxyPoolNode>> RefillAsync(ProxyPoolService pool, ProviderSettings settings,
        int requested, CancellationToken token)
    {
        try
        {
            var batch = await pool.ImportAsync(new ProxyPoolImportRequest
            {
                SourceUrl = settings.SourceUrl,
                ProxyKind = ProxyKind.Socks5,
                ReplaceExisting = true,
                WorkConcurrency = settings.Concurrency
            }, token).ConfigureAwait(false);
            if (batch.Outcome != "Imported" || batch.LatestNodes.Count == 0) return [];
            return batch.LatestNodes.Take(Math.Max(1, requested)).ToArray();
        }
        catch (OperationCanceledException) { return []; }
        catch { return []; }
    }

    private static FileSimulationRequest ToFileRequest(SimulationOptions options, ProviderSettings settings) => new()
    {
        StartRow = settings.StartRow,
        Concurrency = options.Concurrency,
        UseProxyFlow = true,
        PublicHeadersThroughProxy = settings.PublicHeadersThroughProxy,
        PublicHeaderReuse = settings.PublicHeaderReuse,
        DeviceMaxUses = settings.DeviceMaxUses,
        DeviceCooldownSeconds = settings.DeviceCooldownSeconds,
        SkipAfterAccountSuccess = settings.SkipAfterAccountSuccess,
        DebugMode = settings.DebugMode,
        LowIpMode = settings.LowIpMode,
        ProxyTtlSeconds = 60,
        ProxyTimeoutSeconds = settings.TimeoutSeconds,
        ProxyRetryCount = settings.RetryCount,
        UseDevicePool = true,
        ValidateRowFormat = false,
    };

    private static Snapshot SnapshotOf(DataFileView view)
    {
        var phase = view.State switch
        {
            "Preparing" => TaskPhase.Preparing,
            "Completed" => TaskPhase.Completed,
            "Cancelled" => TaskPhase.Cancelled,
            "Failed" => TaskPhase.Faulted,
            "Running" when view.Paused => TaskPhase.Paused,
            _ => TaskPhase.Running
        };
        return new Snapshot(Guid.Parse(view.Id), phase, view.TotalRows,
            view.RowsFinished, view.RowsCommitted, view.RowsCommitted)
        {
            DevicePoolCount = view.DeviceIdle + view.DeviceLeased + view.DeviceRegistering,
            EntryPoolCount = null,
            InFlightCount = (int)Math.Max(0, view.RowsRead.GetValueOrDefault() - view.RowsFinished),
            PreparationRetryCount = view.DevicePreparationFailures
        };
    }

    private static RowView RowOf(DataFileRow row)
    {
        var category = EngineToCategory.TryGetValue(row.Status, out var c) ? c : ResultCategory.Other;
        return new RowView(
            (int)Math.Min(row.LineNumber, int.MaxValue),
            row.Account,
            row.Password,
            ResultCategories.Label(category),
            row.VerificationElapsedMs,
            row.TimeoutCount,
            0,
            1,
            new DeviceUsage(row.DeviceUsed, row.DeviceMaxUses),
            row.Reason);
    }

    public async ValueTask DisposeAsync()
    {
        try { stopping.Cancel(); } catch { }
        workspace.Dispose();
        lock (poolSync) { foreach (var pool in pools.Values) pool.Dispose(); pools.Clear(); }
        await Task.CompletedTask;
    }
}
