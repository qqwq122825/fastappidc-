using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text;
using Node.Contracts.Ui;

namespace Node.Ui.Facade;

/// <summary>
/// <see cref="ITaskFacade"/> 的离线实现。句柄在处理前分配；启动立即返回；
/// 任务推进全部在后台，任何方法都不派发到 UI 同步上下文。
/// 所有者由宿主提供；缺失与越权的 ID 返回同一个错误。
/// </summary>
public sealed class TaskFacade : ITaskFacade, IAsyncDisposable
{
    private const long MaximumFileBytes = 64L * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly string dataRoot;
    private readonly int seed;
    private readonly ConcurrentDictionary<Guid, TaskRun> runs = new();
    private readonly ConcurrentDictionary<Guid, SourceDocument> sources = new();
    private int runSequence;
    private readonly SemaphoreSlim pageGate = new(4, 4);

    public TaskFacade(string dataRoot, int seed = 20261208)
    {
        this.dataRoot = Path.GetFullPath(string.IsNullOrWhiteSpace(dataRoot)
            ? Path.Combine(AppContext.BaseDirectory, "data")
            : dataRoot);
        this.seed = seed;
        Directory.CreateDirectory(Path.Combine(this.dataRoot, "tasks"));
    }

    public string DataRoot => dataRoot;

    public TaskHandle StartLocal(Guid owner, string path, bool prepareOnly)
    {
        var document = Parse(owner, path);
        sources[document.Id] = document;
        var run = Create(document, new SimulationOptions());
        if (!prepareOnly) run.Start();
        return new TaskHandle(run.Id);
    }

    public TaskHandle StartSimulation(Guid owner, Guid sourceId, SimulationOptions options)
    {
        if (!SimulationOptions.IsValidWindow(options.MaxUnacknowledged))
            throw new ArgumentOutOfRangeException(nameof(options), "前冲窗口超出范围。");
        // 句柄既可来自已解析的来源，也可来自 prepareOnly 分配的待启动句柄。
        SourceDocument? document = null;
        if (sources.TryGetValue(sourceId, out var prepared) && prepared.Owner == owner) document = prepared;
        else if (runs.TryGetValue(sourceId, out var pending) && pending.Owner == owner) document = pending.Source;
        if (document is null) throw UnknownTask();
        var run = Create(document, options);
        run.Start();
        return new TaskHandle(run.Id);
    }

    public Snapshot Pause(Guid owner, Guid id, bool paused)
    {
        var run = Find(owner, id);
        run.Pause(paused);
        return run.Snapshot();
    }

    public Snapshot Cancel(Guid owner, Guid id)
    {
        var run = Find(owner, id);
        run.Stop();
        return run.Snapshot();
    }

    public Task<PagedRows> PageAsync(Guid owner, Guid id, ResultCategory category, int page, int size,
        CancellationToken ct = default)
    {
        if (!ResultCategories.IsValid(category)) throw new ArgumentOutOfRangeException(nameof(category));
        if (page < 0) throw new ArgumentOutOfRangeException(nameof(page));
        if (size is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(size));
        var run = Find(owner, id);
        return Task.Run(async () =>
        {
            await pageGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                return run.Page(category, page, size);
            }
            finally { pageGate.Release(); }
        }, ct);
    }

    public Task<long> ExportAsync(Guid owner, Guid id, ResultCategory category, Stream stream,
        CancellationToken ct, IProgress<long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!ResultCategories.IsValid(category)) throw new ArgumentOutOfRangeException(nameof(category));
        var run = Find(owner, id);
        return run.ExportAsync(category, stream, ct, progress);
    }

    public Snapshot Snapshot(Guid owner, Guid id) => Find(owner, id).Snapshot();

    /// <summary>桌面默认视图：当前分类最近 100 条。</summary>
    public Task<ImmutableArray<RowView>> RecentAsync(Guid owner, Guid id, ResultCategory category,
        int limit = 100, CancellationToken ct = default)
    {
        if (!ResultCategories.IsValid(category)) throw new ArgumentOutOfRangeException(nameof(category));
        var run = Find(owner, id);
        return Task.Run(() => { ct.ThrowIfCancellationRequested(); return run.Recent(category, limit); }, ct);
    }

    /// <summary>桌面精确查询：整个已确认前缀内按账号匹配，倒序最多 limit 条。</summary>
    public Task<ImmutableArray<RowView>> SearchAsync(Guid owner, Guid id, ResultCategory category,
        string query, int limit = 100, CancellationToken ct = default)
    {
        if (!ResultCategories.IsValid(category)) throw new ArgumentOutOfRangeException(nameof(category));
        ArgumentNullException.ThrowIfNull(query);
        var run = Find(owner, id);
        return Task.Run(() => { ct.ThrowIfCancellationRequested(); return run.Search(category, query, limit); }, ct);
    }

    /// <summary>登记一个已落盘的来源并返回其 ID，供宿主的上传暂存回调使用。</summary>
    public Guid RegisterSource(Guid owner, string path)
    {
        var document = Parse(owner, path);
        sources[document.Id] = document;
        return document.Id;
    }

    /// <summary>已解析但尚未启动的来源，供宿主在契约外做校验。</summary>
    public int SourceRowCount(Guid owner, Guid sourceId) =>
        sources.TryGetValue(sourceId, out var document) && document.Owner == owner ? document.Rows.Length : 0;

    private TaskRun Create(SourceDocument document, SimulationOptions options)
    {
        var index = Interlocked.Increment(ref runSequence);
        var folder = Path.Combine(dataRoot, "tasks", $"{index:D5}-{document.Id:N}");
        Directory.CreateDirectory(folder);
        var run = new TaskRun(document, options, new SyntheticVerifier(seed), Path.Combine(folder, "results.sqlite"));
        runs[run.Id] = run;
        return run;
    }

    private TaskRun Find(Guid owner, Guid id)
    {
        if (!runs.TryGetValue(id, out var run) || run.Owner != owner) throw UnknownTask();
        return run;
    }

    private static KeyNotFoundException UnknownTask() => new("任务不存在。");

    private static SourceDocument Parse(Guid owner, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("缺少文件路径。", nameof(path));
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new FileNotFoundException("输入文件不存在。", full);
        var length = new FileInfo(full).Length;
        if (length > MaximumFileBytes) throw new InvalidOperationException("输入文件超过单次解析上限。");

        var bytes = File.ReadAllBytes(full);
        var rows = ImmutableArray.CreateBuilder<SourceRow>();
        var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var offset = start;
        while (offset <= bytes.Length)
        {
            var end = Array.IndexOf(bytes, (byte)'\n', offset);
            if (end < 0) end = bytes.Length;
            var lineEnd = end > offset && bytes[end - 1] == (byte)'\r' ? end - 1 : end;
            var span = bytes.AsSpan(offset, Math.Max(0, lineEnd - offset));
            var lineLength = Math.Max(1, end - offset + (end < bytes.Length ? 1 : 0));
            rows.Add(Classify(span, offset, lineLength));
            if (end >= bytes.Length) break;
            offset = end + 1;
        }
        if (rows.Count == 0) rows.Add(new SourceRow(SourceKind.Empty, "", "", 0, 1));
        return new SourceDocument(Guid.NewGuid(), owner, Path.GetFileName(full), rows.ToImmutable());
    }

    private static SourceRow Classify(ReadOnlySpan<byte> span, long offset, long length)
    {
        if (span.Length == 0) return new SourceRow(SourceKind.Empty, "", "", offset, length);
        if (span.Length > TaskRun.MaximumLineBytes) return new SourceRow(SourceKind.TooLong, "", "", offset, length);
        string text;
        try { text = StrictUtf8.GetString(span); }
        catch (DecoderFallbackException) { return new SourceRow(SourceKind.InvalidUtf8, "", "", offset, length); }
        var split = text.IndexOf("----", StringComparison.Ordinal);
        if (split <= 0) return new SourceRow(SourceKind.Empty, "", "", offset, length);
        var account = text[..split];
        var password = text[(split + 4)..];
        if (account.Length == 0 || password.Length == 0) return new SourceRow(SourceKind.Empty, "", "", offset, length);
        return new SourceRow(SourceKind.Verify, account, password, offset, length);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var run in runs.Values) { try { await run.DisposeAsync().ConfigureAwait(false); } catch { } }
        runs.Clear();
        sources.Clear();
    }
}
