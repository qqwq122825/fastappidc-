using System.Collections.Immutable;
using Node.Contracts.Ui;
using Node.Real.Facade;
using Node.Contracts;

namespace OfflineTaskUiHost;

/// <summary>
/// 主面板：左侧任务设置，右侧进度与结果。布局与主界面一致；
/// 所有调用只提交意图并读取快照，任务推进在真实引擎内后台进行。
/// </summary>
internal sealed class DashboardPanel : UserControl
{
    private const int ColumnWidth = 380;

    private readonly RealTaskFacade facade;
    private readonly ProviderSettingsStore store;
    private readonly Guid owner;

    private readonly TextBox sourceUrl = new() { Dock = DockStyle.Fill, PlaceholderText = "粘贴代理提取 API（明文）" };
    private readonly Button saveApi = new() { Text = "保存接口", Dock = DockStyle.Top, Height = 30 };
    private readonly Button probeApi = new() { Text = "测试代理（拉取1个 SOCKS5 → Google）", Dock = DockStyle.Top, Height = 32 };
    private readonly Button openFile = new() { Text = "打开数据 TXT", Dock = DockStyle.Top, Height = 34 };
    private readonly Label dropZone = new()
    {
        Text = "拖入1个TXT文件", Dock = DockStyle.Top, Height = 30,
        TextAlign = ContentAlignment.MiddleCenter, BorderStyle = BorderStyle.FixedSingle, AllowDrop = true
    };
    private readonly Label fileInfo = new() { Dock = DockStyle.Top, Height = 24, ForeColor = Color.FromArgb(74, 96, 114) };
    private readonly NumericUpDown startRow = Field(0, int.MaxValue, 0);
    private readonly NumericUpDown concurrency = Field(1, 8192, 3000);
    private readonly CheckBox lowIpMode = new() { Text = "低IP模式（默认开启）", AutoSize = true, Checked = true };
    private readonly NumericUpDown lowIpPoolTarget = new() { Minimum = 1, Maximum = 8192, Value = FileSimulationRequest.DefaultLowIpPoolTarget, Width = 90, AccessibleName = "低IP模式IP池目标（默认200）" };
    private readonly NumericUpDown retryCount = Field(0, 5, 3);
    private readonly NumericUpDown timeoutSeconds = Field(1, 60, 15);
    private readonly CheckBox throughProxy = new() { Text = "全局代理（勾选=注册/公共头/验证都走代理）", AutoSize = true, Checked = false };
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
    private static readonly string[] CategoryLabels =
        ["密码正确", "密码错误", "未激活", "锁定", "双重验证", "不存在", "超时", "其他"];
    private readonly Label stateText = new() { AutoSize = true, ForeColor = Color.FromArgb(74, 96, 114) };
    private readonly Label estimateText = new() { AutoSize = true, ForeColor = Color.FromArgb(74, 96, 114) };
    private readonly ProgressBar exportProgress = new() { Width = 220, Height = 16, Visible = false, Style = ProgressBarStyle.Continuous, Margin = new Padding(12, 4, 0, 0) };
    private readonly TextBox query = new() { Width = 220, PlaceholderText = "完整账号精确查询" };
    private readonly ComboBox filter = new() { Width = 130, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Button doQuery = new() { Text = "查询", Width = 62 };
    private readonly Button export = new() { Text = "导出", Width = 62 };
    private readonly DataGridView grid = new();
    /// <summary>DataGridView has no public DoubleBuffered switch; without it every per-second
    /// refresh repaints the whole grid and the window visibly stutters.</summary>
    private static void EnableDoubleBuffering(DataGridView view)
    {
        typeof(DataGridView).InvokeMember("DoubleBuffered",
            System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.SetProperty,
            null,view,new object[]{true});
    }
    private readonly Label pager = new() { AutoSize = true };
    private readonly Button previous = new() { Text = "上一页", Width = 76 };
    private readonly Button next = new() { Text = "下一页", Width = 76 };
    private readonly System.Windows.Forms.Timer pulse = new() { Interval = 400 };

    private Guid? preparedHandle;
    private Guid? runHandle;
    private int page;

    internal DashboardPanel(RealTaskFacade facade, ProviderSettingsStore store, Guid owner)
    {
        this.facade = facade;
        this.store = store;
        this.owner = owner;
        Dock = DockStyle.Fill;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 404));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(BuildSettingsColumn(), 0, 0);
        layout.Controls.Add(BuildResultsColumn(), 1, 0);
        Controls.Add(layout);

        filter.Items.AddRange(new object[] { "全部行", "密码正确", "密码错误", "未激活", "锁定", "双重验证", "不存在", "超时", "其他" });
        filter.SelectedIndex = 0;
        BuildGrid();

        start.Click += async (_, _) => await StartAsync().ConfigureAwait(true);
        pause.Click += (_, _) => TogglePause();
        cancel.Click += (_, _) => CancelRun();
        saveApi.Click += (_, _) => { SaveSettings(); stateText.Text = "接口已保存。"; };
        probeApi.Click += async (_, _) => await ProbeAsync().ConfigureAwait(true);
        openFile.Click += (_, _) => ChooseFile();
        exportDetails.Click += async (_, _) => await ExportAsync(ResultCategory.All).ConfigureAwait(true);
        export.Click += async (_, _) => await ExportAsync(SelectedCategory()).ConfigureAwait(true);
        saveConfig.Click += (_, _) => { SaveSettings(); stateText.Text = "任务配置已保存。"; };
        doQuery.Click += async (_, _) => { page = 0; await RefreshAsync().ConfigureAwait(true); };
        previous.Click += async (_, _) => { if (page > 0) { page--; await RefreshAsync().ConfigureAwait(true); } };
        next.Click += async (_, _) => { page++; await RefreshAsync().ConfigureAwait(true); };
        filter.SelectedIndexChanged += async (_, _) => { page = 0; await RefreshAsync().ConfigureAwait(true); };

        dropZone.DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        dropZone.DragDrop += async (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) await PrepareFileAsync(files[0]).ConfigureAwait(true);
        };

        pulse.Tick += async (_, _) => await RefreshAsync().ConfigureAwait(true);
        pulse.Start();
        LoadSettings();
    }

    private Control BuildSettingsColumn()
    {
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.White, Padding = new Padding(12, 8, 12, 12) };
        var column = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1 };
        column.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, ColumnWidth));
        scroll.Controls.Add(column);

        AddRow(column, Heading("任务设置"));
        AddRow(column, Caption("代理 API"));
        sourceUrl.Height = 26; AddRow(column, sourceUrl);
        AddRow(column, saveApi);
        AddRow(column, probeApi);
        AddRow(column, Hint("点击后：拉取1个 SOCKS5 → 访问 Google → 查询出口IP；不启动账号校验。"));
        AddRow(column, Caption("数据文件"));
        AddRow(column, openFile);
        AddRow(column, dropZone);
        AddRow(column, Hint("本地原位读取；网页上传缓存在 data/file-cache。"));
        AddRow(column, fileInfo);
        AddRow(column, Caption("从第几个开始（0=第1个）"));
        AddRow(column, startRow);
        AddRow(column, Hint("填100即从第100个账号开始。"));
        AddRow(column, Caption("并发数"));
        AddRow(column, concurrency);
        AddRow(column, lowIpMode);
        AddRow(column, Caption("IP池目标（低IP模式）"));
        AddRow(column, lowIpPoolTarget);
        AddRow(column, Hint("入口握手失败直接摘除；设备注册/公共头连续失败3次才摘除。活跃线程不受影响；业务503只换IP不删除。低IP目标取“IP池目标”输入框，多IP目标=并发。"));
        AddRow(column, Caption("账号请求重试（额外次数）"));
        AddRow(column, retryCount);
        AddRow(column, Caption("每阶段超时 / 秒"));
        AddRow(column, timeoutSeconds);
        AddRow(column, throughProxy);
        AddRow(column, Caption("公共头使用次数"));
        AddRow(column, headerUses);
        AddRow(column, Caption("设备次数"));
        AddRow(column, deviceUses);
        AddRow(column, Caption("设备冷却 / 秒（0关闭）"));
        AddRow(column, deviceCooldown);
        AddRow(column, skipSuccess);
        AddRow(column, debugMode);
        AddRow(column, exportDetails);
        AddRow(column, saveConfig);

        var actions = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0, 12, 0, 0) };
        actions.Controls.Add(start);
        actions.Controls.Add(pause);
        actions.Controls.Add(cancel);
        var row = column.RowCount++;
        column.Controls.Add(actions, 0, row);
        return scroll;
    }

    private Control BuildResultsColumn()
    {
        var host = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        host.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        host.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        host.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        host.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));

        var progress = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 1, RowCount = 3, Height = 330, BackColor = Color.White };
        progress.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        progress.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        progress.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        progress.Controls.Add(new Label { Text = "进度与结果", AutoSize = true, Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold), ForeColor = Color.FromArgb(25, 48, 67), Margin = new Padding(2, 4, 0, 0) }, 0, 0);

        var metrics = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 3, AutoSize = false, Margin = new Padding(0), BackColor = Color.White };
        for (var i = 0; i < 4; i++) metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        for (var r = 0; r < 3; r++) metrics.RowStyles.Add(new RowStyle(SizeType.Percent, 33.33f));
        AddMetric(metrics, 0, "总数", totalValue);
        AddMetric(metrics, 1, "完成", doneValue);
        AddMetric(metrics, 2, "剩余", leftValue);
        AddMetric(metrics, 3, "平均速度", speedValue);
        for (var i = 0; i < 8; i++) { categoryValues[i] = Metric(); AddMetric(metrics, i + 4, CategoryLabels[i], categoryValues[i]); }
        progress.Controls.Add(metrics, 0, 1);

        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = false, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0) };
        footer.Controls.Add(stateText);
        footer.Controls.Add(new Label { Text = "   ", AutoSize = true });
        footer.Controls.Add(estimateText);
        footer.Controls.Add(exportProgress);
        progress.Controls.Add(footer, 0, 2);
        host.Controls.Add(progress, 0, 0);

        var tools = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 6, 0, 6) };
        tools.Controls.Add(new Label { Text = "结果", AutoSize = true, Margin = new Padding(0, 8, 6, 0) });
        tools.Controls.Add(query);
        tools.Controls.Add(doQuery);
        tools.Controls.Add(filter);
        tools.Controls.Add(export);
        host.Controls.Add(tools, 0, 1);

        host.Controls.Add(grid, 0, 2);
        var nav = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        nav.Controls.Add(previous);
        nav.Controls.Add(next);
        nav.Controls.Add(pager);
        var bottom = new Panel { Dock = DockStyle.Fill };
        bottom.Controls.Add(nav);
        host.Controls.Add(bottom, 0, 3);
        return host;
    }

    private static Label Metric() => new() { Text = "0", AutoSize = true, Font = new Font("Microsoft YaHei UI", 16, FontStyle.Bold), ForeColor = Color.FromArgb(25, 48, 67) };

    private static void AddMetric(TableLayoutPanel table, int index, string caption, Label value)
    {
        var cell = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Margin = new Padding(4) };
        cell.Controls.Add(new Label { Text = caption, AutoSize = true, ForeColor = Color.FromArgb(74, 96, 114) });
        cell.Controls.Add(value);
        table.Controls.Add(cell, index % 4, index / 4);
    }

    private void BuildGrid()
    {
        grid.Dock = DockStyle.Fill;
        grid.ReadOnly = true;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.RowHeadersVisible = false;
        EnableDoubleBuffering(grid);
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.BackgroundColor = Color.White;
        (string, int)[] columns = [
            ("#", 40), ("账号", 150), ("密码", 150), ("状态", 92),
            ("验证耗时", 80), ("SRP计算耗", 84), ("超时次数", 70),
            ("设备ID（缩略）", 110), ("设备型号", 110), ("OS版本", 90),
            ("使用", 64), ("HTTP", 56), ("业务码", 90), ("阶段", 80)
        ];
        foreach (var (header, weight) in columns)
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = header, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable });
    }

    private static string FileStatus(string state) => state switch
    {
        "Skipped" => "已跳过", "PasswordCorrect" => "密码正确", "PasswordIncorrect" => "密码错误",
        "NotActivated" => "未激活", "Locked" => "锁定", "TwoFactor" => "双重验证",
        "NotExists" => "不存在", "Timeout" => "超时", "Other" => "其他",
        "Parsed" => "已解析（未业务校验）", "Empty" => "空行", "InvalidUtf8" => "编码错误", "TooLong" => "行过长",
        _ => state
    };

    private static string StageText(int? stage) => stage switch
    {
        0 => "准备", 1 => "请求", 2 => "响应", 3 => "业务", _ => stage?.ToString() ?? ""
    };

    private static Label Heading(string text) => new() { Text = text, AutoSize = true, Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold), ForeColor = Color.FromArgb(25, 48, 67) };
    private static Label Caption(string text) => new() { Text = text, AutoSize = true, TextAlign = ContentAlignment.MiddleLeft };
    private static Label Hint(string text) => new() { Text = text, AutoSize = true, MaximumSize = new Size(ColumnWidth, 0), ForeColor = Color.FromArgb(74, 96, 114) };

    private static void AddRow(TableLayoutPanel column, Control control)
    {
        if (control is Label label && label.AutoSize) label.MaximumSize = new Size(ColumnWidth, 0);
        else { control.Width = ColumnWidth; }
        control.Margin = new Padding(0, 3, 0, 2);
        var row = column.RowCount++;
        column.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        column.Controls.Add(control, 0, row);
    }

    private static NumericUpDown Field(decimal min, decimal max, decimal value) => new() { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), ThousandsSeparator = true };

    private void LoadSettings()
    {
        var s = store.Load();
        sourceUrl.Text = s.SourceUrl;
        startRow.Value = Math.Clamp((decimal)(long)Math.Min(s.StartRow, int.MaxValue), startRow.Minimum, startRow.Maximum);
        concurrency.Value = Math.Clamp(s.Concurrency, concurrency.Minimum, concurrency.Maximum);
        retryCount.Value = Math.Clamp(s.RetryCount, retryCount.Minimum, retryCount.Maximum);
        timeoutSeconds.Value = Math.Clamp(s.TimeoutSeconds, timeoutSeconds.Minimum, timeoutSeconds.Maximum);
        headerUses.Value = Math.Clamp(s.PublicHeaderReuse, headerUses.Minimum, headerUses.Maximum);
        deviceUses.Value = Math.Clamp(s.DeviceMaxUses, deviceUses.Minimum, deviceUses.Maximum);
        deviceCooldown.Value = Math.Clamp(s.DeviceCooldownSeconds, deviceCooldown.Minimum, deviceCooldown.Maximum);
        lowIpMode.Checked = s.LowIpMode;
        lowIpPoolTarget.Value = Math.Clamp(s.LowIpPoolTarget <= 0 ? FileSimulationRequest.DefaultLowIpPoolTarget : s.LowIpPoolTarget, 1, 8192);
        throughProxy.Checked = s.PublicHeadersThroughProxy;
        skipSuccess.Checked = s.SkipAfterAccountSuccess;
        debugMode.Checked = s.DebugMode;
    }

    private ProviderSettings SaveSettings()
    {
        var s = new ProviderSettings
        {
            SourceUrl = sourceUrl.Text.Trim(),
            Concurrency = (int)concurrency.Value,
            RetryCount = (int)retryCount.Value,
            TimeoutSeconds = (int)timeoutSeconds.Value,
            PublicHeaderReuse = (int)headerUses.Value,
            DeviceMaxUses = (int)deviceUses.Value,
            DeviceCooldownSeconds = (int)deviceCooldown.Value,
            StartRow = (long)startRow.Value,
            LowIpMode = lowIpMode.Checked,
            LowIpPoolTarget = lowIpMode.Checked ? (int)Math.Clamp(lowIpPoolTarget.Value, 1, 8192) : (int)concurrency.Value,
            PublicHeadersThroughProxy = throughProxy.Checked,
            SkipAfterAccountSuccess = skipSuccess.Checked,
            DebugMode = debugMode.Checked
        };
        // 保留安全字段（端口/密码/外部访问），避免普通配置保存时覆盖。
        var existing = store.Load();
        s.ListenPort = existing.ListenPort;
        s.AccessPassword = existing.AccessPassword;
        s.ExternalHttp = existing.ExternalHttp;
        try { store.Save(s); } catch (Exception error) { stateText.Text = "配置无效：" + error.Message; }
        return s;
    }

    private async Task ProbeAsync()
    {
        probeApi.Enabled = false;
        stateText.Text = "正在拉取节点并测试…";
        try
        {
            var s = SaveSettings();
            if (string.IsNullOrWhiteSpace(s.SourceUrl)) { stateText.Text = "未填写代理 API。"; return; }
            var nodes = await facade.ExtractForProbeAsync(s.SourceUrl, CancellationToken.None).ConfigureAwait(true);
            stateText.Text = nodes.Count > 0 ? $"测试通过 · 提取 {nodes.Count} 个节点 · {nodes[0]}" : "测试失败：无有效节点。";
        }
        catch (Exception error) { stateText.Text = "测试失败：" + error.Message; }
        finally { probeApi.Enabled = true; }
    }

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
            stateText.Text = "正在识别编码…";
            var handle = facade.StartLocal(owner, path, true);
            preparedHandle = handle.Id;
            runHandle = null; page = 0;
            fileInfo.Text = $"{info.Name} · {info.Length:N0} 字节";
            stateText.Text = "已选择，点开始后才读取。";
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception error) { stateText.Text = "未能读取文件：" + error.Message; }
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
                DeviceUses: (int)deviceUses.Value)
            {
                LowIpMode = lowIpMode.Checked,
                LowIpPoolTarget = lowIpMode.Checked ? (int)Math.Clamp(lowIpPoolTarget.Value, 1, 8192) : null
            };
            var handle = facade.StartSimulation(owner, preparedHandle.Value, options);
            runHandle = handle.Id;
            page = 0;
            stateText.Text = "已受理，后台正在准备。";
            start.Enabled = false; pause.Enabled = true; cancel.Enabled = true;
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception error) { stateText.Text = "未开始：" + error.Message; }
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
        1 => ResultCategory.Correct, 2 => ResultCategory.Incorrect, 3 => ResultCategory.Inactive, 4 => ResultCategory.Locked,
        5 => ResultCategory.TwoFactor, 6 => ResultCategory.Missing, 7 => ResultCategory.TimedOut, 8 => ResultCategory.Other,
        _ => ResultCategory.All
    };

    private async Task ExportAsync(ResultCategory category)
    {
        if (runHandle is not Guid id) { stateText.Text = "没有可导出的任务。"; return; }
        long committed;
        try { committed = facade.Snapshot(owner, id).Committed; }
        catch { committed = 0; }
        using var dialog = new SaveFileDialog
        {
            Filter = category == ResultCategory.All ? "压缩包|*.zip" : "文本|*.txt",
            FileName = RealTaskFacade.ExportFileName(category, committed)
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        var final = dialog.FileName;
        var temp = final + ".part";
        long expected;
        try { expected = category == ResultCategory.All ? facade.Snapshot(owner, id).Committed : facade.Counts(owner, id)[(int)category - 1]; }
        catch { expected = 0; }
        exportProgress.Style = expected > 0 ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
        exportProgress.Maximum = expected > 0 ? (int)Math.Min(expected, int.MaxValue) : 100;
        exportProgress.Value = 0;
        exportProgress.Visible = true;
        var progress = new Progress<long>(n =>
        {
            stateText.Text = $"正在导出… {n:N0} 行";
            if (expected > 0) exportProgress.Value = (int)Math.Min(n, exportProgress.Maximum);
        });
        try
        {
            await using (var stream = File.Create(temp))
            {
                var written = await facade.ExportAsync(owner, id, category, stream, CancellationToken.None, progress).ConfigureAwait(true);
                stateText.Text = $"已导出 {written:N0} 行 → {Path.GetFileName(final)}";
                exportProgress.Value = exportProgress.Maximum;
            }
            File.Move(temp, final, overwrite: true);
        }
        catch (Exception error)
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            stateText.Text = "导出失败：" + error.Message;
        }
        finally
        {
            exportProgress.Visible = false;
            exportProgress.Style = ProgressBarStyle.Continuous;
        }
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
            var totalKnown = facade.TotalKnown(owner, id);
            var rowsRead = facade.RowsRead(owner, id);
            var shownTotal = Math.Max(snapshot.Total, rowsRead);
            totalValue.Text = totalKnown ? snapshot.Total.ToString("N0") : (rowsRead > 0 ? rowsRead.ToString("N0") + "+" : "统计中");
            doneValue.Text = snapshot.Committed.ToString("N0");
            // 剩余按"待返回"（已返回 = max(committed, handedOff)），与平均速度口径一致。
            var returned = Math.Max(snapshot.Committed, snapshot.HandedOff);
            var remaining = Math.Max(0, shownTotal - returned);
            leftValue.Text = totalKnown ? remaining.ToString("N0") : "—";

            var rate = facade.RowsPerSecond(owner, id);
            speedValue.Text = rate > 0 ? $"{rate:N1}/秒" : "—";
            if (remaining == 0 && snapshot.Committed < snapshot.Total)
                estimateText.Text = "结果已返回，正在写入";
            else if (remaining == 0)
                estimateText.Text = rate > 0 ? $"{rate * 3600:N0} 条/小时" : "— 条/小时";
            else
            {
                var seconds = (long)(remaining / rate);
                var h = seconds / 3600;
                var m = seconds % 3600 / 60;
                var sec = seconds % 60;
                estimateText.Text = rate > 0
                    ? $"{rate * 3600:N0} 条/小时 · 预计剩余 {h}:{m:00}:{sec:00}"
                    : "— 条/小时 · 预计剩余 计算中";
            }

            var counts = facade.Counts(owner, id);
            for (var i = 0; i < 8; i++) categoryValues[i].Text = counts[i].ToString("N0");

            stateText.Text = facade.StatusText(owner, id);
            if (snapshot.IsClosed) { start.Enabled = true; pause.Enabled = false; cancel.Enabled = false; pause.Text = "暂停"; }

            var rows = facade.PageRowsEx(owner, id, SelectedCategory(), 0, 100);
            // 差异更新：每秒 Clear/Add 100×14 个单元格会触发整表布局与重绘，高并发下表现为"卡卡的"。
            var cells = rows.Rows.Select(row => new object[]
            {
                row.LineNumber.ToString(), row.Account ?? "", row.Password ?? "", FileStatus(row.Status),
                row.VerificationElapsedMs > 0 ? $"{row.VerificationElapsedMs} ms" : "—",
                row.SrpComputeMicroseconds > 0 ? $"{row.SrpComputeMicroseconds} μs" : "—",
                row.TimeoutCount,
                row.DeviceId ?? "", row.DeviceModel ?? "", row.DeviceOsVersion ?? "",
                row.DeviceMaxUses > 0 ? $"{row.DeviceUsed}/{row.DeviceMaxUses}" : "—",
                row.HttpStatus is > 0 ? row.HttpStatus.Value.ToString() : "",
                row.BusinessCode ?? "", StageText(row.Stage)
            }).ToArray();
            grid.SuspendLayout();
            if (grid.Rows.Count != cells.Length)
            {
                grid.Rows.Clear();
                foreach (var row in cells) grid.Rows.Add(row);
            }
            else
            {
                for (var i = 0; i < cells.Length; i++)
                for (var j = 0; j < cells[i].Length && j < grid.Columns.Count; j++)
                    if (!Equals(grid.Rows[i].Cells[j].Value, cells[i][j])) grid.Rows[i].Cells[j].Value = cells[i][j];
            }
            grid.ResumeLayout();
            pager.Text = $"第1页 · 每页100行 · 共 {rows.Total:N0} 行";
            previous.Visible = false;
            next.Visible = false;
        }
        catch (Exception error) { stateText.Text = "刷新失败：" + error.Message; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { pulse.Stop(); pulse.Dispose(); }
        base.Dispose(disposing);
    }
}
