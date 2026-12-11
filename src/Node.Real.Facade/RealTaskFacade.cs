using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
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
    private Task? disposeTask;
    private readonly CancellationTokenSource stopping = new();

    public RealTaskFacade(string dataRoot)
    {
        var legacy = (Environment.GetEnvironmentVariable("NODE_APPLE_MODE") ?? "").Trim();
        if (legacy.Equals("simulate", StringComparison.OrdinalIgnoreCase) ||
            legacy.Equals("sim", StringComparison.OrdinalIgnoreCase) ||
            legacy.Equals("mock", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("离线模拟模式已移除，请删除 NODE_APPLE_MODE=simulate 配置后重试。");
        this.dataRoot = Path.GetFullPath(dataRoot);
        Directory.CreateDirectory(this.dataRoot);
        // main 的真实 Apple 工作区：设备注册 + GSA 校验 + Anisette 公共头。
        var apple = AppleVerificationSettings.FromEnvironment(this.dataRoot);
        var anisette = new AppleAnisetteClient(apple);
        workspace = new DataFileWorkspace(this.dataRoot,
            new AppleDeviceRegistrar(anisette),
            new AppleGsaVerifier(apple, anisette),
            ephemeralHistory: true);
        store = new ProviderSettingsStore(this.dataRoot);
    }

    public string DataRoot => dataRoot;

    /// <summary>契约外：引擎工作区，供主界面风格端点复用上传/导出/清理。</summary>
    public DataFileWorkspace Workspace => workspace;
    private ILocalTaskService? localService;
    public ILocalTaskService Local => localService ??= new LocalTaskService(workspace);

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
            // 始终读 SQLite 已提交前缀，避免运行中内存缓存与统计不一致导致表格空。
            var dataPage = workspace.PageCommitted(Key(owner), id.ToString("N"), engineCategory, page + 1, size);
            var rows = dataPage.Rows.Select(RowOf).ToImmutableArray();
            return new PagedRows(page, size, dataPage.Total, rows);
        }, ct);
    }

    public async Task<long> ExportAsync(Guid owner, Guid id, ResultCategory category, Stream stream,
        CancellationToken ct, IProgress<long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var key = Key(owner);
        var idStr = id.ToString("N");
        if (category != ResultCategory.All)
        {
            // 单分类：账号----密码 TXT；返回逻辑行数而非字节数。
            long rows = 0;
            await workspace.ExportAccountPasswordAsync(key, idStr, CategoryToEngine[category],
                stream, ct, (_, count) => { rows = count; progress?.Report(count); }).ConfigureAwait(false);
            return rows;
        }
        // 全量：有记录的分类才打包，条目名带行数（对齐主界面的按需 + 计数格式）。
        var credential = new (string Category, string Name)[]
        {
            ("PasswordCorrect","密码正确"), ("PasswordIncorrect","密码错误"),
            ("NotActivated","未激活"), ("Locked","锁定"), ("TwoFactor","双重验证"),
            ("NotExists","不存在"), ("Timeout","超时"), ("Other","其他"),
            ("Parsed","解析成功未验证"), ("Skipped","已成功跳过")
        };
        var physical = new (string Category, string Name)[]
        {
            ("Empty","空行"), ("InvalidUtf8","编码错误"), ("TooLong","行过长")
        };
        long totalRows = 0;
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var (engineCategory, name) in credential)
        {
            var count = CategoryCount(key, idStr, engineCategory);
            if (count == 0) continue;
            var entry = archive.CreateEntry($"{name}({count})_账号密码.txt", CompressionLevel.Optimal);
            await using var entryStream = entry.Open();
            long categoryRows = 0;
            try
            {
                await workspace.ExportAccountPasswordAsync(key, idStr, engineCategory, entryStream, ct,
                    (_, c) => categoryRows = c).ConfigureAwait(false);
            }
            catch (FormatException) { }
            totalRows += categoryRows;
            progress?.Report(totalRows);
        }
        foreach (var (engineCategory, name) in physical)
        {
            var count = CategoryCount(key, idStr, engineCategory);
            if (count == 0) continue;
            var entry = archive.CreateEntry($"{name}({count})_物理行号.txt", CompressionLevel.Optimal);
            await using var entryStream = entry.Open();
            var lineRows = await ExportPhysicalLineNumbersAsync(key, idStr, engineCategory, entryStream, ct).ConfigureAwait(false);
            totalRows += lineRows;
            progress?.Report(totalRows);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
        return totalRows;
    }

    /// <summary>导出文件名（带 UTC+8 时间与行数），对齐主界面命名。</summary>
    public static string ExportFileName(ResultCategory category, long rows)
    {
        var time = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd_HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture);
        var name = category == ResultCategory.All ? "全部结果" : ResultCategories.Label(category);
        var ext = category == ResultCategory.All ? "zip" : "txt";
        return $"{time}_{name}({rows.ToString(System.Globalization.CultureInfo.InvariantCulture)})_账号密码.{ext}";
    }

    private long CategoryCount(string owner, string id, string category)
        => workspace.PageCommitted(owner, id, category, 1, 1).Total;

    private async Task<long> ExportPhysicalLineNumbersAsync(string owner, string id, string category, Stream output, CancellationToken ct)
    {
        long rows = 0;
        long page = 1;
        var newline = Encoding.UTF8.GetBytes("\r\n");
        while (true)
        {
            var dataPage = workspace.PageCommitted(owner, id, category, page, 500);
            if (dataPage.Rows.Count == 0) break;
            foreach (var row in dataPage.Rows)
            {
                var bytes = Encoding.UTF8.GetBytes(row.LineNumber.ToString(System.Globalization.CultureInfo.InvariantCulture));
                await output.WriteAsync(bytes, ct).ConfigureAwait(false);
                await output.WriteAsync(newline, ct).ConfigureAwait(false);
                rows++;
            }
            if (dataPage.Rows.Count < 500) break;
            page++;
        }
        return rows;
    }

    public Snapshot Snapshot(Guid owner, Guid id)
    {
        var view = workspace.Get(Key(owner), id.ToString("N"));
        return SnapshotOf(view);
    }

    /// <summary>任务步骤/诊断描述：阶段、设备、代理池、并发、最新问题。</summary>
    public string StatusText(Guid owner, Guid id)
    {
        var view = workspace.Get(Key(owner), id.ToString("N"));
        var phase = view.State switch
        {
            "Preparing" => "准备中",
            "Completed" => "已完成",
            "Cancelled" => "已终止",
            "Failed" => "任务失败",
            "Running" when view.Stopping => "停止中（不再领号，等待已领取线程入库）",
            "Running" when view.Paused => "已暂停（不再领号，已领取线程继续）",
            _ => "验证中"
        };
        var device = $"设备 注册{view.DeviceRegistering}/使用{view.DeviceLeased}/空闲{view.DeviceIdle}（准备失败{view.DevicePreparationFailures}）";
        var proxy = $"代理 可用{view.ProxyPoolUsable}/补池{view.ProxyPoolAvailable}/冷却{view.ProxyPoolCooling}";
        var flight = $"并发 在飞{view.InFlight}/峰值{view.PeakInFlight}";
        var latest = view.LatestIssue.Length > 0
            ? $" · 最新：{view.LatestIssue}" + (view.LatestIssueRow > 0 ? $"（第{view.LatestIssueRow}行）" : "")
            : "";
        var error = view.Error.Length > 0 && view.Error != view.LatestIssue ? $" · {view.Error}" : "";
        return $"{phase} · {device} · {proxy} · {flight}{latest}{error}";
    }

    /// <summary>已读行数（预读分批推进，扫描中逐步增加）。</summary>
    public long RowsRead(Guid owner, Guid id)
    {
        var view = workspace.Get(Key(owner), id.ToString("N"));
        return view.RowsRead ?? 0;
    }

    /// <summary>契约外：返回引擎原生视图（供主界面样式网页的直接端点使用）。</summary>
    public DataFileView ViewOf(Guid owner, Guid id) => workspace.Get(Key(owner), id.ToString("N"));
    /// <summary>历史任务的只读视图（历史窗口用 GET /files/{id} 打开）。</summary>
    public DataFileView SelectHistory(Guid owner, string id) => workspace.SelectHistory(Key(owner), id);
    /// <summary>删除一条历史记录（历史窗口用 POST /files/history/{id}/delete）。</summary>
    public object DeleteHistory(Guid owner, string id) => workspace.DeleteHistory(Key(owner), id);

    /// <summary>契约外：启动任务并返回引擎原生视图。</summary>
    public DataFileView StartSimulationNative(Guid owner, Guid sourceId, SimulationOptions options)
    {
        var key = Key(owner);
        var settings = store.Load();
        if (string.IsNullOrWhiteSpace(settings.SourceUrl)) throw new InvalidOperationException("请先保存代理 API。");
        var pool = GetPool(key);
        var first = Extract(pool, settings, 1);
        return workspace.StartSimulation(key, sourceId.ToString("N"),
            ToFileRequest(options, settings), first,
            (requested, token) => RefillAsync(pool, settings, requested, token));
    }

    /// <summary>契约外：返回引擎原生分页。</summary>
    public DataFilePage PageRows(Guid owner, Guid id, string category, int page, int size, string query = "")
        => workspace.PageCommitted(Key(owner), id.ToString("N"), category, page + 1, size, query);

    /// <summary>契约外：完整行投影（含 SRP/设备/HTTP/业务码/阶段），供 14 列网格显示。</summary>
    public DataFilePage PageRowsEx(Guid owner, Guid id, ResultCategory category, int page, int size)
    {
        var engineCategory = category == ResultCategory.All ? "all" : CategoryToEngine[category];
        var committed = workspace.PageCommitted(Key(owner), id.ToString("N"), engineCategory, page + 1, size);
        if (committed.Rows.Count > 0 || engineCategory == "all") return committed;
        // 计数器统计的是"已产生"，结果表只暴露有序提交前缀；任务运行中两者会出现缺口
        // （一个慢行卡住提交头时，后面的行就查不到）。此时回退到实时队列，把待提交行也显示出来。
        var view = workspace.Get(Key(owner), id.ToString("N"));
        if (view.State != "Running") return committed;
        var live = workspace.Page(Key(owner), id.ToString("N"), engineCategory, 1, size);
        return live.Rows.Count > 0 ? live : committed;
    }

    /// <summary>总行数是否已确定（扫描中返回 false，UI 显示“统计中”）。</summary>
    public bool TotalKnown(Guid owner, Guid id)
    {
        var view = workspace.Get(Key(owner), id.ToString("N"));
        return view.TotalRows > 0 || !(view.RowsRead > 0);
    }

    /// <summary>累计平均速度（条/秒，引擎维护，含全部分类）。</summary>
    public double RowsPerSecond(Guid owner, Guid id)
    {
        var view = workspace.Get(Key(owner), id.ToString("N"));
        return view.RowsPerSecond;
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
        MaxBufferedRows = settings.MaxBufferedRows,
        StartRow = settings.StartRow,
        Concurrency = options.Concurrency,
        UseProxyFlow = true,
        PublicHeadersThroughProxy = settings.PublicHeadersThroughProxy,
        PublicHeaderReuse = options.HeaderUses ?? settings.PublicHeaderReuse,
        DeviceMaxUses = options.DeviceUses ?? settings.DeviceMaxUses,
        DeviceCooldownSeconds = settings.DeviceCooldownSeconds,
        SkipAfterAccountSuccess = settings.SkipAfterAccountSuccess,
        DebugMode = settings.DebugMode,
        LowIpMode = options.LowIpMode ?? settings.LowIpMode,
        LowIpPoolTarget = options.LowIpPoolTarget ?? settings.LowIpPoolTarget,
        ProxyTtlSeconds = 60,
        ProxyTimeoutSeconds = options.TimeoutSeconds ?? settings.TimeoutSeconds,
        ProxyRetryCount = options.Retries ?? settings.RetryCount,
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
            "Failed" or "Interrupted" => TaskPhase.Faulted,
            "Running" when view.Stopping => TaskPhase.Draining,
            "Running" when view.Paused => TaskPhase.Paused,
            _ => TaskPhase.Running
        };
        var handedOff = Math.Max(view.RowsFinished, view.RowsCommitted);
        return new Snapshot(Guid.Parse(view.Id), phase, view.TotalRows,
            handedOff, view.RowsCommitted, view.RowsCommitted)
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

    public ValueTask DisposeAsync()
    {
        lock(poolSync)
        {
            if(disposeTask is not null)return new ValueTask(disposeTask);
            var drain=workspace.DisposeAsync();
            if(drain.IsCompletedSuccessfully)
            {
                stopping.Cancel();
                foreach(var pool in pools.Values)pool.Dispose();pools.Clear();
                disposeTask=Task.CompletedTask;
            }
            else disposeTask=FinishDisposeAsync(drain);
            return new ValueTask(disposeTask);
        }
    }
    private async Task FinishDisposeAsync(ValueTask drain)
    {
        try { await drain.ConfigureAwait(false); }
        finally
        {
            stopping.Cancel();
            lock(poolSync) { foreach(var pool in pools.Values)pool.Dispose();pools.Clear(); }
        }
    }
}
