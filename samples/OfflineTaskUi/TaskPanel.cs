using System.Collections.Immutable;
using System.Windows.Forms;
using Node.Contracts.Ui;
using OfflineDesktop;

namespace OfflineTaskUi;

/// <summary>A desktop view of one owner's offline task. It never opens a task database.</summary>
public sealed class TaskPanel : UserControl
{
    private const int RowLimit = 100;
    private readonly Func<Guid, Guid, ResultCategory, string?, CancellationToken, Task<ImmutableArray<RowView>>>? readDesktopRows;
    private readonly ITaskFacade facade;
    private readonly Guid owner;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private readonly Button choose = Button("taskChoose", "选择 TXT"), start = Button("taskStart", "开始任务"),
        pause = Button("taskPause", "暂停"), stop = Button("taskCancel", "终止任务"),
        lookupSubmit = Button("taskLookupSubmit", "查询"), lookupRecent = Button("taskLookupRecent", "返回最近"),
        export = Button("taskExport", "导出");
    private readonly Label file = Label("taskFile", "可拖入合成 TXT 文件"),
        totals = Label("taskTotals", "尚未开始"), lookupStatus = Label("taskLookupStatus", "最近 0 条"),
        notice = Label("taskNotice", "");
    private readonly TextBox lookup = new() { Name = "taskLookupText", Width = 203, MaxLength = 254,
        AccessibleName = "精确查询合成账号或模拟邮箱", PlaceholderText = "合成账号或模拟邮箱" };
    private readonly NumericUpDown concurrency = Number("taskConcurrency", 1, 256, 3),
        timeout = Number("taskTimeout", 1, 6, 5), retries = Number("taskRetries", 0, 3, 1),
        headerUses = Number("taskHeaderUses", 1, 1000, 5), deviceUses = Number("taskDeviceUses", 1, 1000, 29),
        window = Number("taskWindow", 0, SimulationOptions.MaximumWindow, 0);
    private readonly ComboBox category = List("taskCategory",
        Enum.GetValues<ResultCategory>().Select(ResultCategories.Label).ToArray());
    private readonly DataGridView grid = new()
    {
        Name = "taskRows", Dock = DockStyle.Fill, ReadOnly = true, VirtualMode = true,
        AllowUserToAddRows = false, AllowUserToDeleteRows = false, RowHeadersVisible = false
    };
    private ImmutableArray<RowView> rows = [];
    private string? path;
    private Guid? task;
    private Snapshot? snapshot;
    private (Guid Task, ResultCategory Category, string? Account, long Prefix)? loaded;
    private string? exactAccount;
    private bool invalidLookup;
    private long viewGeneration;
    private bool closed;
    private CancellationTokenSource? activeRead;
    private Task pendingCancellation = Task.CompletedTask;
    private CancellationTokenSource? exporting;
    private long exportCount;

    public TaskPanel(ITaskFacade facade, Guid owner) : this(facade, owner, null) { }

    /// <summary>The host reader returns up to 100 matching committed rows in descending line order.
    /// A null account requests the newest rows in the current filter; a supplied account is exact.
    /// The host enforces ownership on every read and observes cancellation.</summary>
    public TaskPanel(ITaskFacade facade, Guid owner,
        Func<Guid, Guid, ResultCategory, string?, CancellationToken, Task<ImmutableArray<RowView>>>? readDesktopRows)
    {
        this.readDesktopRows = readDesktopRows;
        if (readDesktopRows == null)
        {
            lookup.PlaceholderText = "宿主未接入精确查询";
            lookupSubmit.Text = "查询（未接入）";
        }
        this.facade = facade ?? throw new ArgumentNullException(nameof(facade));
        if (owner == Guid.Empty) throw new ArgumentException("An owner must be assigned by the host.", nameof(owner));
        this.owner = owner;
        Dock = DockStyle.Fill;
        AllowDrop = true;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(10) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 6; i++) layout.RowStyles.Add(new RowStyle(i == 4 ? SizeType.Percent : SizeType.AutoSize, i == 4 ? 100 : 0));
        layout.Controls.Add(Bar(choose, file, start, pause, stop), 0, 0);
        layout.Controls.Add(Bar(Label("", "并发"), concurrency, Label("", "超时(秒)"), timeout, Label("", "重试"), retries,
            Label("", "公共头次数"), headerUses, Label("", "设备次数"), deviceUses, Label("", "前冲上限(0=自动)"), window), 0, 1);
        layout.Controls.Add(totals, 0, 2);
        layout.Controls.Add(Bar(category, lookup, lookupSubmit, lookupRecent, lookupStatus, export), 0, 3);
        layout.Controls.Add(grid, 0, 4);
        layout.Controls.Add(notice, 0, 5);
        Controls.Add(layout);
        string[] headers = ["行号", "账号", "密码", "结果分类", "耗时(ms)", "超时次数", "入口切换次数", "尝试次数", "设备用量(used/max)", "原因文案"];
        foreach (string caption in headers)
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = caption, SortMode = DataGridViewColumnSortMode.NotSortable, Width = caption == "原因文案" ? 210 : 125 });
        grid.CellValueNeeded += (_, e) =>
        {
            if ((uint)e.RowIndex >= (uint)rows.Length) return;
            var r = rows[e.RowIndex];
            e.Value = e.ColumnIndex switch {
                0 => r.Number, 1 => r.Account, 2 => r.Password, 3 => r.Outcome, 4 => r.ElapsedMs,
                5 => r.TimeoutCount, 6 => r.EntrySwitchCount, 7 => r.AttemptCount,
                8 => $"{r.DeviceUsage.Used}/{r.DeviceUsage.Max}", 9 => r.Reason, _ => null
            };
        };
        choose.Click += (_, _) => { using var d = new OpenFileDialog { Filter = "合成 TXT|*.txt" }; if (d.ShowDialog(this) == DialogResult.OK) SelectLocalFile(d.FileName); };
        DragEnter += (_, e) => e.Effect = CanChoose && e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) => { if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths) SelectLocalFile(paths[0]); };
        start.Click += (_, _) => Start();
        pause.Click += (_, _) => Intent(cancel: false);
        stop.Click += (_, _) => Intent(cancel: true);
        category.SelectedIndexChanged += (_, _) => ChangeResults();
        lookupSubmit.Click += (_, _) => SubmitLookup();
        lookupRecent.Click += (_, _) => ShowRecent();
        lookup.TextChanged += (_, _) =>
        {
            if (lookup.TextLength == 0 && (exactAccount != null || invalidLookup)) ShowRecent();
            else UpdateButtons();
        };
        lookup.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            SubmitLookup();
        };
        export.Click += async (_, _) => await ExportAsync();
        timer.Tick += (_, _) => RefreshFromSnapshot();
        UpdateButtons();
    }

    private static Button Button(string name, string caption) => new() { Name = name, Text = caption, AutoSize = true };
    private static Label Label(string name, string caption) => new() { Name = name, Text = caption, AutoSize = true, Padding = new Padding(2, 6, 2, 2) };
    private static NumericUpDown Number(string name, int min, int max, int value) => new() { Name = name, Minimum = min, Maximum = max, Value = value, Width = 58 };
    private static ComboBox List(string name, string[] values)
    {
        var c = new ComboBox { Name = name, DropDownStyle = ComboBoxStyle.DropDownList };
        c.Items.AddRange(values); c.SelectedIndex = 0; return c;
    }
    private static FlowLayoutPanel Bar(params Control[] children)
    {
        var b = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true };
        b.Controls.AddRange(children); return b;
    }
    private bool CanChoose => !closed && exporting == null && (task == null || snapshot is { IsClosed: true });
    private ResultCategory Filter => (ResultCategory)category.SelectedIndex;

    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Guid? CurrentTaskId => task;

    /// <summary>Attach on the UI thread after the facade confirms that this owner can read the task.
    /// A failed lookup leaves the current binding unchanged. Switching views never cancels a run.</summary>
    public bool AttachTask(Guid id)
    {
        if (closed || exporting != null || id == Guid.Empty) return false;
        Snapshot nextSnapshot;
        try { nextSnapshot = facade.Snapshot(owner, id); }
        catch (Exception e) when (Recoverable(e)) { return false; }
        if (nextSnapshot.Id != id) return false;
        if (task != id)
        {
            task = id; snapshot = null; path = null;
            file.Text = "已连接已有任务";
            ShowRecent();
        }
        notice.Text = "已连接当前任务。";
        SetSnapshot(nextSnapshot);
        return true;
    }

    /// <summary>Remember the selection only. The start command owns all preparation.</summary>
    public void SelectLocalFile(string path)
    {
        if (!CanChoose) return;
        if (string.IsNullOrWhiteSpace(path) || !string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase))
        { notice.Text = "请选择合成 TXT 文件。"; return; }
        this.path = path;
        task = null; snapshot = null; ShowRecent();
        totals.Text = "尚未开始";
        file.Text = Path.GetFileName(path);
        notice.Text = "已选择，点开始后才读取。";
        UpdateButtons();
    }
    private void Start()
    {
        if (!CanChoose || path is null) return;
        Guid? sourceId = null;
        try
        {
            var options = new SimulationOptions((int)concurrency.Value, (int)timeout.Value, (int)retries.Value,
                HeaderUses: (int)headerUses.Value, DeviceUses: (int)deviceUses.Value)
                { MaxUnacknowledged = window.Value == 0 ? null : (int)window.Value };
            sourceId = facade.StartLocal(owner, path, prepareOnly: true).Id;
            task = facade.StartSimulation(owner, sourceId.Value, options).Id;
            sourceId = null; // the run now owns its preparation
            snapshot = null;
            notice.Text = "已受理，后台正在准备。";
            ShowRecent();
            RefreshFromSnapshot();
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            // If run admission failed, do not leave a preparation we alone requested running.
            if (sourceId is Guid src) try { facade.Cancel(owner, src); } catch (Exception err) when (Recoverable(err)) { }
            notice.Text = "任务提交失败。";
        }
        UpdateButtons();
    }
    private void Intent(bool cancel)
    {
        if (task is not Guid id || (!cancel && snapshot is null)) return;
        try { SetSnapshot(cancel ? facade.Cancel(owner, id) : facade.Pause(owner, id, snapshot?.Phase != TaskPhase.Paused)); }
        catch (Exception e) when (Recoverable(e)) { notice.Text = "操作未确认，正在刷新任务状态。"; }
    }
    private void RefreshFromSnapshot()
    {
        if (closed || task is not Guid id) return;
        try { SetSnapshot(facade.Snapshot(owner, id)); }
        catch (Exception e) when (Recoverable(e)) { notice.Text = "快照暂不可用，保留上次数据。"; }
        if (exporting != null) notice.Text = $"正在导出 {Interlocked.Read(ref exportCount):N0} 行";
    }
    private void SetSnapshot(Snapshot s)
    {
        if (closed || s.Id != task) return;
        snapshot = s;
        string summary = $"{PhaseName(s.Phase)}　总数 {s.Total:N0}　已交接 {s.HandedOff:N0}　已提交 {s.Committed:N0}　待提交 {s.Pending:N0}　恢复前缀 {s.Checkpoint:N0}";
        if (s.DevicePoolCount.HasValue || s.EntryPoolCount.HasValue || s.InFlightCount.HasValue || s.PreparationRetryCount.HasValue)
        {
            static string N(long? value) => value?.ToString("N0") ?? "—";
            summary += $"　设备池 {N(s.DevicePoolCount)}　入口池 {N(s.EntryPoolCount)}　在飞 {N(s.InFlightCount)}　准备重试 {N(s.PreparationRetryCount)}";
        }
        if (totals.Text != summary) totals.Text = summary;
        UpdateButtons();
        _ = ReadRowsAsync();
    }
    private static string PhaseName(TaskPhase p) => p switch {
        TaskPhase.Preparing => "准备中", TaskPhase.Ready => "就绪", TaskPhase.Running => "运行中", TaskPhase.Paused => "已暂停",
        TaskPhase.Draining => "正在收尾", TaskPhase.Completed => "已完成", TaskPhase.Cancelled => "已终止", _ => "任务失败"
    };

    private void ShowRecent()
    {
        exactAccount = null;
        invalidLookup = false;
        lookup.Clear();
        ChangeResults();
    }

    private void SubmitLookup()
    {
        if (closed || task == null) return;
        if (string.IsNullOrWhiteSpace(lookup.Text)) { ShowRecent(); return; }
        if (readDesktopRows == null || !OfflineFixtureInput.TryAccount(lookup.Text, out var account))
        {
            exactAccount = null;
            invalidLookup = true;
            ChangeResults();
            lookupStatus.Text = readDesktopRows == null ? "宿主未接入精确查询。" : "请输入完整合成账号或模拟邮箱，例如 demo001@example.test。";
            return;
        }
        exactAccount = account;
        invalidLookup = false;
        ChangeResults();
    }

    private void ChangeResults()
    {
        viewGeneration++;
        CancelRead();
        loaded = null;
        SetRows([]);
        if (!invalidLookup) lookupStatus.Text = task == null ? "最近 0 条" :
            (exactAccount == null ? "正在读取最近结果…" : $"正在查询 {exactAccount}…");
        UpdateButtons();
        _ = ReadRowsAsync();
    }

    private void CancelRead()
    {
        if (activeRead is { IsCancellationRequested: false } pending) pendingCancellation = pending.CancelAsync();
    }

    private async Task ReadRowsAsync()
    {
        if (activeRead != null || closed || invalidLookup || !IsHandleCreated || task is not Guid id || snapshot == null) return;
        string? account = exactAccount;
        // A submitted search is a point-in-time query. Refresh it only on explicit submission or filter change.
        var wanted = (Task: id, Category: Filter, Account: account, Prefix: account == null ? snapshot.Checkpoint : -1L);
        if (loaded == wanted) return;
        long generation = viewGeneration;
        using var cts = new CancellationTokenSource();
        activeRead = cts;
        pendingCancellation = Task.CompletedTask;
        try
        {
            var items = readDesktopRows != null
                ? await readDesktopRows(owner, id, wanted.Category, account, cts.Token)
                : await DesktopRecentRows.ReadAsync(facade, owner, id, wanted.Category, cts.Token);
            if (closed || !IsHandleCreated || cts.IsCancellationRequested || generation != viewGeneration) return;
            if (items.IsDefault || items.Length > RowLimit) throw new InvalidDataException();
            for (int i = 0; i < items.Length; i++)
                if (items[i].Number < 1 || (i > 0 && items[i - 1].Number <= items[i].Number) ||
                    (account != null && !string.Equals(account, items[i].Account, StringComparison.Ordinal)))
                    throw new InvalidDataException();
            SetRows(items);
            lookupStatus.Text = account == null ? $"最近 {items.Length} 条（最多 100 条）" :
                items.Length == 0 ? $"未找到 {account} 的已提交结果。" : $"{account} · 显示最近 {items.Length} 条匹配（最多 100 条）";
            loaded = wanted;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception e) when (Recoverable(e))
        {
            if (!closed && generation == viewGeneration)
            {
                lookupStatus.Text = account == null ? "最近结果读取失败，下次刷新重试。" : "查询失败，请重新查询。";
                if (account != null) loaded = wanted;
            }
        }
        finally
        {
            try { await pendingCancellation; }
            catch (Exception e) when (Recoverable(e)) { if (!closed) notice.Text = "上一项读取未能正常取消。"; }
            activeRead = null;
            if (!closed)
            {
                UpdateButtons();
                if (generation != viewGeneration) _ = ReadRowsAsync();
            }
        }
    }

    private void SetRows(ImmutableArray<RowView> value)
    {
        rows = value.IsDefault ? [] : value;
        if (grid.RowCount != rows.Length) grid.RowCount = rows.Length;
        grid.Invalidate();
    }
    private void UpdateButtons()
    {
        choose.Enabled = concurrency.Enabled = timeout.Enabled = retries.Enabled = headerUses.Enabled = deviceUses.Enabled = window.Enabled = CanChoose;
        start.Enabled = CanChoose && path != null;
        pause.Enabled = snapshot?.Phase is TaskPhase.Running or TaskPhase.Paused;
        pause.Text = snapshot?.Phase == TaskPhase.Paused ? "继续" : "暂停";
        stop.Enabled = task.HasValue && (snapshot == null || (!snapshot.IsClosed && snapshot.Phase != TaskPhase.Draining));
        lookup.Enabled = lookupSubmit.Enabled = task.HasValue && readDesktopRows != null;
        lookupRecent.Enabled = task.HasValue && (exactAccount != null || invalidLookup || lookup.TextLength != 0);
        export.Enabled = exporting != null || snapshot is { IsClosed: true };
        export.Text = exporting == null ? "导出" : "取消导出";
    }
    private sealed class ExportCounter(Action<long> report) : IProgress<long> { public void Report(long value) => report(value); }
    private async Task ExportAsync()
    {
        if (exporting != null) { exporting.Cancel(); return; }
        if (task is not Guid id || snapshot is not { IsClosed: true }) return;
        var filter = Filter;
        bool all = filter == ResultCategory.All;
        using var dialog = new SaveFileDialog { Filter = all ? "ZIP|*.zip" : "TXT|*.txt", DefaultExt = all ? "zip" : "txt", AddExtension = true, OverwritePrompt = true };
        if (dialog.ShowDialog(this) != DialogResult.OK || closed || task != id) return;
        string destination = dialog.FileName;
        using var cts = new CancellationTokenSource();
        exporting = cts; Interlocked.Exchange(ref exportCount, 0); UpdateButtons();
        try
        {
            var count = await Task.Run(async () =>
            {
                string temp = Path.Combine(Path.GetDirectoryName(destination)!, "." + Guid.NewGuid().ToString("N") + ".part");
                try
                {
                    long written;
                    await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                        written = await facade.ExportAsync(owner, id, filter, output, cts.Token, new ExportCounter(v => Interlocked.Exchange(ref exportCount, v))).ConfigureAwait(false);
                    cts.Token.ThrowIfCancellationRequested();
                    File.Move(temp, destination, true);
                    return written;
                }
                finally { File.Delete(temp); }
            });
            if (!closed) notice.Text = $"已导出 {count:N0} 行。";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { if (!closed) notice.Text = "导出已取消。"; }
        catch (Exception e) when (Recoverable(e)) { if (!closed) notice.Text = "导出失败，请检查目标文件夹。"; }
        finally { exporting = null; if (!closed) UpdateButtons(); }
    }
    private static bool Recoverable(Exception e) => e is not OutOfMemoryException and not AccessViolationException;
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); if (!closed) timer.Start(); }
    protected override void OnHandleDestroyed(EventArgs e) { if (!closed) { timer.Stop(); viewGeneration++; CancelRead(); } base.OnHandleDestroyed(e); }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !closed) { closed = true; timer.Stop(); timer.Dispose(); CancelRead(); exporting?.Cancel(); }
        base.Dispose(disposing);
    }
}
