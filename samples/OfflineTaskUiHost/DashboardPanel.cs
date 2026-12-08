using Node.Contracts.Ui;
using Node.Ui.Facade;

namespace OfflineTaskUiHost;

/// <summary>
/// 主面板：左侧任务设置，右侧进度与结果。所有调用只提交意图并读取快照，
/// 任务推进全部在后台进行，界面线程不等待任何长活。
/// </summary>
internal sealed class DashboardPanel : UserControl
{
    private readonly TaskFacade facade;
    private readonly ProviderSettingsStore store;
    private readonly Guid owner;

    private readonly TextBox sourceUrl = new() { Dock = DockStyle.Fill };
    private readonly Button saveApi = new() { Text = "保存接口", Dock = DockStyle.Top, Height = 28 };
    private readonly Button probeApi = new() { Text = "测试代理（拉取1个 SOCKS5 → Google）", Dock = DockStyle.Top, Height = 30 };
    private readonly Button openFile = new() { Text = "打开数据 TXT", Dock = DockStyle.Top, Height = 32 };
    private readonly Label dropZone = new()
    {
        Text = "拖入1个TXT文件", Dock = DockStyle.Top, Height = 30,
        TextAlign = ContentAlignment.MiddleCenter, BorderStyle = BorderStyle.FixedSingle, AllowDrop = true
    };
    private readonly Label fileInfo = new() { Dock = DockStyle.Top, Height = 24, ForeColor = Color.FromArgb(74, 96, 114) };
    private readonly NumericUpDown startRow = Field(0, int.MaxValue, 0);
    private readonly NumericUpDown concurrency = Field(1, 8192, 3000);
    private readonly CheckBox lowIpMode = new() { Text = "低IP模式（默认开启）", AutoSize = true, Checked = true };
    private readonly NumericUpDown retryCount = Field(0, 5, 3);
    private readonly NumericUpDown timeoutSeconds = Field(1, 60, 15);
    private readonly CheckBox throughProxy = new() { Text = "公共头走代理", AutoSize = true, Checked = true };
    private readonly NumericUpDown headerUses = Field(1, 1_000_000, 5);
    private readonly NumericUpDown deviceUses = Field(1, 2_147_483_647, 29);
    private readonly NumericUpDown deviceCooldown = Field(0, 3600, 0);
    private readonly CheckBox skipSuccess = new() { Text = "成功账号自动跳过", AutoSize = true, Checked = true };
    private readonly CheckBox debugMode = new() { Text = "调试模式（额外记录设备/代理/请求轨迹）", AutoSize = true };
    private readonly Button exportDetails = new() { Text = "导出业务详情TXT", Dock = DockStyle.Top, Height = 28 };
    private readonly Button saveConfig = new() { Text = "保存任务配置（全局目录）", Dock = DockStyle.Top, Height = 28 };
    private readonly Button start = new() { Text = "开始验证", Width = 116, Height = 34 };
    private readonly Button pause = new() { Text = "暂停", Width = 116, Height = 34, Enabled = false };
    private readonly Button cancel = new() { Text = "终止任务", Width = 116, Height = 34, Enabled = false };

    private readonly Label totalValue = Metric(), doneValue = Metric(), leftValue = Metric(), speedValue = Metric();
    private readonly Label[] categoryValues = new Label[8];
    private readonly Label stateText = new() { AutoSize = true, ForeColor = Color.FromArgb(74, 96, 114) };
    private readonly Label estimateText = new() { AutoSize = true, ForeColor = Color.FromArgb(74, 96, 114) };
    private readonly TextBox query = new() { Width = 220 };
    private readonly ComboBox filter = new() { Width = 130, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button doQuery = new() { Text = "查询", Width = 62 };
    private readonly Button export = new() { Text = "导出", Width = 62 };
    private readonly Button clearView = new() { Text = "清空界面", Width = 86 };
    private readonly DataGridView grid = new();
    private readonly Label pager = new() { AutoSize = true };
    private readonly System.Windows.Forms.Timer pulse = new() { Interval = 400 };

    private Guid? preparedHandle;
    private Guid? runHandle;
    private long lastCommitted;
    private double rowsPerSecond;
    private DateTime lastSample = DateTime.UtcNow;
    private int viewGeneration;

    internal DashboardPanel(TaskFacade facade, ProviderSettingsStore store, Guid owner)
    {
        this.facade = facade;
        this.store = store;
        this.owner = owner;
        Dock = DockStyle.Fill;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 404));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var settingsHost = BuildSettingsColumn();
        settingsHost.Dock = DockStyle.Fill;
        layout.Controls.Add(settingsHost, 0, 0);
        var resultsHost = BuildResultsColumn();
        resultsHost.Dock = DockStyle.Fill;
        layout.Controls.Add(resultsHost, 1, 0);
        Controls.Add(layout);

        filter.Items.AddRange(new object[] { "全部行", "密码正确", "密码错误", "未激活", "锁定", "双重验证", "不存在", "超时", "其他" });
        filter.SelectedIndex = 0;
        BuildGrid();

        start.Click += async (_, _) => await StartAsync().ConfigureAwait(true);
        pause.Click += (_, _) => TogglePause();
        cancel.Click += (_, _) => CancelRun();
        saveApi.Click += (_, _) => { SaveSettings(); stateText.Text = "接口已保存。"; };
        probeApi.Click += (_, _) => stateText.Text = "接口格式已校验；测试入口未启用。";
        openFile.Click += (_, _) => ChooseFile();
        exportDetails.Click += async (_, _) => await ExportAsync(ResultCategory.All).ConfigureAwait(true);
        export.Click += async (_, _) => await ExportAsync(SelectedCategory()).ConfigureAwait(true);
        saveConfig.Click += (_, _) => { SaveSettings(); stateText.Text = "任务配置已保存。"; };
        doQuery.Click += async (_, _) => await RefreshAsync().ConfigureAwait(true);
        clearView.Click += (_, _) => ClearView();
        filter.SelectedIndexChanged += async (_, _) => await RefreshAsync().ConfigureAwait(true);

        dropZone.AllowDrop = true;
        dropZone.DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        dropZone.DragDrop += async (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) await PrepareFileAsync(files[0]).ConfigureAwait(true);
        };

        pulse.Tick += async (_, _) => await RefreshAsync().ConfigureAwait(true);
        pulse.Start();
    }

    private void LoadSettings()
    {
        var saved = store.Load();
        sourceUrl.Text = saved.SourceUrl;
        startRow.Value = Math.Clamp((decimal)(long)Math.Min(saved.StartRow, int.MaxValue), startRow.Minimum, startRow.Maximum);
        concurrency.Value = Math.Clamp(saved.Concurrency, concurrency.Minimum, concurrency.Maximum);
        retryCount.Value = Math.Clamp(saved.RetryCount, retryCount.Minimum, retryCount.Maximum);
        timeoutSeconds.Value = Math.Clamp(saved.TimeoutSeconds, timeoutSeconds.Minimum, timeoutSeconds.Maximum);
        headerUses.Value = Math.Clamp(saved.PublicHeaderReuse, headerUses.Minimum, headerUses.Maximum);
        deviceUses.Value = Math.Clamp(saved.DeviceMaxUses, deviceUses.Minimum, deviceUses.Maximum);
        deviceCooldown.Value = Math.Clamp(saved.DeviceCooldownSeconds, deviceCooldown.Minimum, deviceCooldown.Maximum);
        lowIpMode.Checked = saved.LowIpMode;
        throughProxy.Checked = saved.PublicHeadersThroughProxy;
        skipSuccess.Checked = saved.SkipAfterAccountSuccess;
        debugMode.Checked = saved.DebugMode;
    }

    private ProviderSettings SaveSettings()
    {
        var settings = new ProviderSettings
        {
            SourceUrl = sourceUrl.Text.Trim(),
            ProxyKind = ProviderSettings.ProxyKinds[0],
            Concurrency = (int)concurrency.Value,
            RetryCount = (int)retryCount.Value,
            TimeoutSeconds = (int)timeoutSeconds.Value,
            PublicHeaderReuse = (int)headerUses.Value,
            DeviceMaxUses = (int)deviceUses.Value,
            DeviceCooldownSeconds = (int)deviceCooldown.Value,
            StartRow = (long)startRow.Value,
            LowIpMode = lowIpMode.Checked,
            PublicHeadersThroughProxy = throughProxy.Checked,
            SkipAfterAccountSuccess = skipSuccess.Checked,
            DebugMode = debugMode.Checked
        };
        try { store.Save(settings); }
        catch (Exception error) { stateText.Text = "配置无效：" + error.Message; }
        return settings;
    }

    private const int ColumnWidth = 380;

    private Control BuildSettingsColumn()
    {
        var scroll = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            BackColor = Color.White,
            Padding = new Padding(12, 8, 12, 12)
        };
        var column = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1,
            BackColor = Color.White,
            Padding = Padding.Empty,
            Margin = Padding.Empty
        };
        column.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, ColumnWidth));
        scroll.Controls.Add(column);

        AddRow(column, Heading("任务设置"), 30);
        AddRow(column, Caption("代理 API"), 20);
        sourceUrl.Height = 26;
        sourceUrl.PlaceholderText = "粘贴代理提取 API";
        AddRow(column, sourceUrl, 28);
        AddRow(column, saveApi, 30);
        AddRow(column, probeApi, 32);
        AddRow(column, Hint("点击后：拉取1个 SOCKS5 → 访问 Google → 查询出口 IP；不启动账号校验。"), 34);

        AddRow(column, Caption("数据文件"), 24);
        AddRow(column, openFile, 34);
        AddRow(column, dropZone, 32);
        AddRow(column, Hint("本地原位读取；网页上传缓存在 data/file-cache。"), 22);
        AddRow(column, fileInfo, 24);

        AddRow(column, Caption("从第几个开始（0=第1个）"), 20);
        AddRow(column, startRow, 26);
        AddRow(column, Hint("填100即从第100个账号开始。"), 20);

        AddRow(column, Caption("并发数"), 20);
        AddRow(column, concurrency, 26);
        AddRow(column, lowIpMode, 24);
        AddRow(column, Hint("入口握手失败直接摘除；设备注册/公共头连续失败3次才摘除。活跃线程不受影响；业务503只换IP不删除。低IP目标200，多IP目标=并发。"), 46);
        AddRow(column, Hint("IP池状态：未启动（目标200；首次补满，之后可用入口低于100才补池）。"), 34);

        AddRow(column, Caption("账号请求重试（额外次数）"), 20);
        AddRow(column, retryCount, 26);
        AddRow(column, Caption("每阶段超时 / 秒"), 20);
        AddRow(column, timeoutSeconds, 26);
        AddRow(column, throughProxy, 24);
        AddRow(column, Caption("公共头使用次数"), 20);
        AddRow(column, headerUses, 26);
        AddRow(column, Caption("设备次数"), 20);
        AddRow(column, deviceUses, 26);
        AddRow(column, Caption("设备冷却 / 秒（0关闭）"), 20);
        AddRow(column, deviceCooldown, 26);
        AddRow(column, skipSuccess, 24);
        AddRow(column, debugMode, 24);
        AddRow(column, exportDetails, 30);
        AddRow(column, saveConfig, 30);

        var actions = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = new Padding(0, 12, 0, 0)
        };
        actions.Controls.Add(start);
        actions.Controls.Add(pause);
        actions.Controls.Add(cancel);
        var row = column.RowCount++;
        column.Controls.Add(actions, 0, row);
        return scroll;
    }

    private Control BuildResultsColumn()
    {
        var host = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
        host.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        host.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        host.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var progress = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 1, RowCount = 3, Height = 330, BackColor = Color.White };
        progress.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        progress.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        progress.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        progress.Controls.Add(new Label
        {
            Text = "进度与结果", AutoSize = true, Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
            ForeColor = Color.FromArgb(25, 48, 67), Margin = new Padding(2, 4, 0, 0)
        }, 0, 0);
        var metrics = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 3,
            AutoSize = false, Margin = new Padding(0), BackColor = Color.White
        };
        for (var i = 0; i < 4; i++) metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        for (var r = 0; r < 3; r++) metrics.RowStyles.Add(new RowStyle(SizeType.Percent, 33.33f));
        AddMetric(metrics, 0, "总数", totalValue);
        AddMetric(metrics, 1, "完成", doneValue);
        AddMetric(metrics, 2, "剩余", leftValue);
        AddMetric(metrics, 3, "速度", speedValue);
        for (var i = 0; i < 8; i++)
        {
            categoryValues[i] = Metric();
            AddMetric(metrics, i + 4, CategoryLabels[i], categoryValues[i]);
        }
        progress.Controls.Add(metrics, 0, 1);
        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = false, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0) };
        footer.Controls.Add(stateText);
        footer.Controls.Add(new Label { Text = "   ", AutoSize = true });
        footer.Controls.Add(estimateText);
        progress.Controls.Add(footer, 0, 2);
        host.Controls.Add(progress, 0, 0);

        var tools = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 6, 0, 6) };
        tools.Controls.Add(new Label { Text = "结果", AutoSize = true, Margin = new Padding(0, 8, 6, 0) });
        query.PlaceholderText = "完整邮箱精确查询（最多100条）";
        tools.Controls.Add(query);
        tools.Controls.Add(doQuery);
        tools.Controls.Add(filter);
        tools.Controls.Add(export);
        tools.Controls.Add(clearView);
        host.Controls.Add(tools, 0, 1);

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 34 };
        var nav = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        nav.Controls.Add(pager);
        bottom.Controls.Add(nav);
        host.Controls.Add(grid, 0, 2);
        host.Controls.Add(bottom, 0, 3);
        host.RowCount = 4;
        host.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        host.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        host.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        host.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        return host;
    }

    private static readonly string[] CategoryLabels =
        ["密码正确", "密码错误", "未激活", "锁定", "双重验证", "不存在", "超时", "其他"];

    private static Label Metric() => new()
    {
        Text = "0", AutoSize = true,
        Font = new Font("Segoe UI", 16, FontStyle.Bold),
        ForeColor = Color.FromArgb(25, 48, 67)
    };

    private static void AddMetric(TableLayoutPanel table, int index, string caption, Label value)
    {
        var row = index / 4;
        var column = index % 4;
        var cell = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Margin = new Padding(4) };
        cell.Controls.Add(new Label { Text = caption, AutoSize = true, ForeColor = Color.FromArgb(74, 96, 114) });
        cell.Controls.Add(value);
        table.Controls.Add(cell, column, row);
    }

    private void BuildGrid()
    {
        grid.Dock = DockStyle.Fill;
        grid.ReadOnly = true;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.RowHeadersVisible = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.BackgroundColor = Color.White;
        (string Header, int Weight)[] columns =
        [
            ("#", 46), ("账号", 150), ("密码", 150), ("状态", 92), ("验证耗时", 84),
            ("超时次数", 78), ("尝试次数", 78), ("入口切换", 78), ("使用", 70)
        ];
        foreach (var (header, weight) in columns)
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = header, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable });
    }

    private static Label Heading(string text) => new()
    {
        Text = text, AutoSize = true,
        Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
        ForeColor = Color.FromArgb(25, 48, 67),
        TextAlign = ContentAlignment.MiddleLeft
    };

    private static Label Caption(string text) => new()
    {
        Text = text, AutoSize = true, TextAlign = ContentAlignment.MiddleLeft
    };

    private static Label Hint(string text) => new()
    {
        Text = text, AutoSize = true, ForeColor = Color.FromArgb(74, 96, 114), TextAlign = ContentAlignment.TopLeft
    };

    private static void AddRow(TableLayoutPanel column, Control control, int height)
    {
        if (control is Label label && label.AutoSize)
        {
            label.MaximumSize = new Size(ColumnWidth, 0);
            label.Margin = new Padding(0, 4, 0, 2);
        }
        else
        {
            control.Width = ColumnWidth;
            control.Height = height;
            control.Margin = new Padding(0, 2, 0, 2);
        }
        var row = column.RowCount++;
        column.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        column.Controls.Add(control, 0, row);
    }

    private static NumericUpDown Field(decimal min, decimal max, decimal value) => new()
    {
        Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), ThousandsSeparator = true
    };

    private void ChooseFile()
    {
        using var dialog = new OpenFileDialog { Filter = "TXT|*.txt|所有文件|*.*" };
        if (dialog.ShowDialog(this) == DialogResult.OK) _ = PrepareFileAsync(dialog.FileName);
    }

    private async Task PrepareFileAsync(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { stateText.Text = "文件不存在。"; return; }
            stateText.Text = "正在检查编码…";
            var staging = Path.Combine(facade.DataRoot, "uploads");
            var normalized = TextNormalization.Normalize(path, staging, CancellationToken.None);
            if (normalized.Converted)
                stateText.Text = $"已转码：{normalized.Label} · {normalized.Bytes:N0} 字节";
            var handle = facade.StartLocal(owner, normalized.Path, prepareOnly: true);
            preparedHandle = handle.Id;
            runHandle = null;
            lastCommitted = 0; rowsPerSecond = 0;
            fileInfo.Text = normalized.Converted
                ? $"{info.Name} · {info.Length:N0} → {normalized.Bytes:N0} 字节 · {normalized.Label}"
                : $"{info.Name} · {info.Length:N0} 字节 · {normalized.Label}";
            if (!normalized.Converted) stateText.Text = "已选择，点开始后才读取。";
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception error)
        {
            stateText.Text = "未能读取文件：" + error.Message;
        }
    }

    private async Task StartAsync()
    {
        if (preparedHandle is null) { stateText.Text = "请先选择数据 TXT。"; return; }
        try
        {
            var options = new SimulationOptions(
                Concurrency: (int)concurrency.Value,
                TimeoutSeconds: (int)timeoutSeconds.Value,
                Retries: (int)retryCount.Value,
                HeaderUses: (int)headerUses.Value,
                DeviceUses: (int)deviceUses.Value);
            var handle = facade.StartSimulation(owner, preparedHandle.Value, options);
            runHandle = handle.Id;
            lastCommitted = 0; rowsPerSecond = 0;
            stateText.Text = "已受理，后台正在准备。";
            start.Enabled = false; pause.Enabled = true; cancel.Enabled = true;
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception error)
        {
            stateText.Text = "未开始：" + error.Message;
        }
    }

    private void TogglePause()
    {
        if (runHandle is not Guid id) return;
        try
        {
            var snapshot = facade.Pause(owner, id, pause.Text == "暂停");
            pause.Text = snapshot.Phase == TaskPhase.Paused ? "继续" : "暂停";
            stateText.Text = snapshot.Phase == TaskPhase.Paused ? "已暂停（仅关闭领号）。" : "已继续。";
        }
        catch (Exception error) { stateText.Text = "操作失败：" + error.Message; }
    }

    private void CancelRun()
    {
        if (runHandle is not Guid id) return;
        try
        {
            var snapshot = facade.Cancel(owner, id);
            stateText.Text = snapshot.IsClosed ? "已终止。" : "正在收尾。";
            cancel.Enabled = false; pause.Enabled = false;
        }
        catch (Exception error) { stateText.Text = "操作失败：" + error.Message; }
    }

    private ResultCategory SelectedCategory() => filter.SelectedIndex switch
    {
        1 => ResultCategory.Correct,
        2 => ResultCategory.Incorrect,
        3 => ResultCategory.Inactive,
        4 => ResultCategory.Locked,
        5 => ResultCategory.TwoFactor,
        6 => ResultCategory.Missing,
        7 => ResultCategory.TimedOut,
        8 => ResultCategory.Other,
        _ => ResultCategory.All
    };

    private async Task ExportAsync(ResultCategory category)
    {
        if (runHandle is not Guid id) { stateText.Text = "没有可导出的任务。"; return; }
        using var dialog = new SaveFileDialog
        {
            Filter = category == ResultCategory.All ? "压缩包|*.zip" : "文本|*.txt",
            FileName = category == ResultCategory.All ? "导出.zip" : "导出.txt"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            await using var stream = File.Create(dialog.FileName);
            var written = await facade.ExportAsync(owner, id, category, stream, CancellationToken.None).ConfigureAwait(true);
            stateText.Text = $"已导出 {written:N0} 行。";
        }
        catch (Exception error) { stateText.Text = "导出失败：" + error.Message; }
    }

    private async Task RefreshAsync()
    {
        if (runHandle is not Guid id)
        {
            if (preparedHandle is Guid pending)
            {
                var preview = facade.Snapshot(owner, pending);
                totalValue.Text = preview.Total.ToString("N0");
                doneValue.Text = "0"; leftValue.Text = preview.Total.ToString("N0"); speedValue.Text = "—";
            }
            return;
        }
        try
        {
            var snapshot = facade.Snapshot(owner, id);
            totalValue.Text = snapshot.Total.ToString("N0");
            doneValue.Text = snapshot.Committed.ToString("N0");
            var remaining = Math.Max(0, snapshot.Total - snapshot.Committed);
            leftValue.Text = remaining.ToString("N0");

            var now = DateTime.UtcNow;
            var elapsed = (now - lastSample).TotalSeconds;
            if (elapsed >= 0.3)
            {
                var delta = snapshot.Committed - lastCommitted;
                if (delta > 0) rowsPerSecond = delta / elapsed;
                lastCommitted = snapshot.Committed;
                lastSample = now;
            }
            speedValue.Text = rowsPerSecond > 0 ? $"{rowsPerSecond:N0}/秒" : "—";
            estimateText.Text = rowsPerSecond > 0 && remaining > 0
                ? $"约 {TimeSpan.FromSeconds(remaining / rowsPerSecond):hh\\:mm\\:ss} 后完成"
                : "";

            var counts = snapshot.VerificationCounts;
            if (counts is not null)
            {
                long[] values = [counts.Correct, counts.Incorrect, counts.Inactive, counts.Locked,
                    counts.TwoFactor, counts.Missing, counts.TimedOut, counts.Other];
                for (var i = 0; i < 8; i++) categoryValues[i].Text = values[i].ToString("N0");
            }

            stateText.Text = snapshot.Phase switch
            {
                TaskPhase.Preparing => "准备中",
                TaskPhase.Ready => "就绪",
                TaskPhase.Running => snapshot.Pending > 0 ? $"运行中 · 待提交 {snapshot.Pending:N0}" : "运行中",
                TaskPhase.Paused => "已暂停",
                TaskPhase.Draining => "正在收尾",
                TaskPhase.Completed => "已完成",
                TaskPhase.Cancelled => "已终止",
                _ => "任务失败"
            };
            if (snapshot.IsClosed) { start.Enabled = true; pause.Enabled = false; cancel.Enabled = false; pause.Text = "暂停"; }

            var generation = viewGeneration;
            var needle = query.Text.Trim();
            var category = SelectedCategory();
            var rows = needle.Length > 0
                ? await facade.SearchAsync(owner, id, category, needle, 100).ConfigureAwait(true)
                : await facade.RecentAsync(owner, id, category, 100).ConfigureAwait(true);
            if (generation != viewGeneration) return; // 清空界面后到达的结果不回填
            grid.SuspendLayout();
            grid.Rows.Clear();
            foreach (var row in rows)
            {
                grid.Rows.Add(row.Number, row.Account, row.Password, row.Outcome,
                    row.ElapsedMs == 0 ? "—" : $"{row.ElapsedMs} ms",
                    row.TimeoutCount, row.AttemptCount, row.EntrySwitchCount,
                    row.DeviceUsage.Max > 0 ? $"{row.DeviceUsage.Used}/{row.DeviceUsage.Max}" : "—");
            }
            grid.ResumeLayout();
            pager.Text = needle.Length > 0
                ? $"查询命中 {rows.Length} 条（最多100条，按行号倒序）"
                : $"最近 {rows.Length} 条 · 共 {snapshot.Committed:N0} 行";
        }
        catch (Exception error) { stateText.Text = "刷新失败：" + error.Message; }
    }

    private void ClearView()
    {
        if (runHandle is Guid id)
        {
            try
            {
                if (!facade.Snapshot(owner, id).IsClosed)
                {
                    stateText.Text = "任务结束前不能清空界面。";
                    return;
                }
            }
            catch (KeyNotFoundException) { }
        }
        viewGeneration++;
        preparedHandle = null;
        runHandle = null;
        query.Text = "";
        filter.SelectedIndex = 0;
        grid.Rows.Clear();
        totalValue.Text = "0"; doneValue.Text = "0"; leftValue.Text = "0"; speedValue.Text = "—";
        foreach (var value in categoryValues) value.Text = "0";
        pager.Text = "";
        stateText.Text = "已清空界面；任务文件仍保留。";
        start.Enabled = true; pause.Enabled = false; cancel.Enabled = false; pause.Text = "暂停";
        rowsPerSecond = 0; lastCommitted = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { pulse.Stop(); pulse.Dispose(); }
        base.Dispose(disposing);
    }
}
