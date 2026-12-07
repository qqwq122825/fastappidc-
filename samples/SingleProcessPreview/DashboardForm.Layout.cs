using System.Drawing;
using System.Windows.Forms;

namespace SingleProcessPreview;

internal sealed partial class DashboardForm : Form
{
    private static readonly Color Ink = Color.FromArgb(20, 36, 52);
    private static readonly Color Muted = Color.FromArgb(84, 105, 126);
    private static readonly Color Accent = Color.FromArgb(0, 100, 98);
    private static readonly Color Paper = Color.FromArgb(245, 247, 251);
    private readonly Font ui = new("Microsoft YaHei UI", 9.5F);
    private readonly Font bold = new("Microsoft YaHei UI", 10.5F, FontStyle.Bold);
    private readonly Font number = new("Segoe UI", 18F, FontStyle.Bold);
    private readonly NumericUpDown parallel = Numeric("scaleConcurrency", 1, 256, 3);
    private readonly NumericUpDown timeout = Numeric("scaleTimeout", 1, 6, 5);
    private readonly NumericUpDown retry = Numeric("scaleRetries", 0, 3, 1);
    private readonly NumericUpDown headerUses = Numeric("scaleHeaderUses", 1, 1000, 5);
    private readonly NumericUpDown deviceUses = Numeric("scaleDeviceUses", 1, 1000, 29);
    private readonly ToolTip tips = new();
    private readonly ComboBox speed = new() { Name = "scaleSpeed", DropDownStyle = ComboBoxStyle.DropDownList,
        Dock = DockStyle.Fill, AccessibleName = "虚拟时钟倍率" };
    private readonly Button start = Action("scaleStart", "开始任务", true);
    private readonly Button pause = Action("scalePause", "暂停");
    private readonly Button stop = Action("scaleStop", "终止任务");
    private readonly Button settingsButton = Action("scaleSettings", "设置");
    private readonly ContextMenuStrip settingsMenu = new() { Name = "scaleSettingsMenu", ShowImageMargin = false };
    private readonly ToolStripMenuItem web = new("网页访问") { Name = "scaleWeb" };
    private readonly ToolStripMenuItem capacity = new("容量演示") { Name = "scaleCapacity" };
    private readonly Button export = Action("scaleExport", "导出");
    private readonly Button clear = Action("scaleClear", "清空界面");
    private readonly Button debugToggle = Action("scaleDebug", "开启调试模式");
    private readonly Button debugCopy = new() { Name = "scaleDebugCopy", Text = "复制路径", AutoSize = true,
        Dock = DockStyle.Fill, Margin = new Padding(6, 0, 0, 0), Padding = Padding.Empty,
        FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = Accent, Enabled = false };
    private readonly Label debugStatus = Line("调试日志已关闭");
    private readonly TextBox debugPath = new() { Name = "scaleDebugPath", Dock = DockStyle.Fill,
        ReadOnly = true, AccessibleName = "调试日志文件路径", BorderStyle = BorderStyle.FixedSingle,
        BackColor = Color.White, Margin = new Padding(0, 4, 0, 4) };
    private readonly TextBox taskDirectory = new() { Name = "scaleTaskDirectory",
        AccessibleName = "本实例任务数据库目录", Dock = DockStyle.Fill, ReadOnly = true,
        BorderStyle = BorderStyle.FixedSingle, BackColor = Color.White, Margin = new Padding(0, 2, 0, 3) };
    private readonly TableLayoutPanel debugLocation = new() { Name = "scaleDebugLocation", ColumnCount = 2,
        RowCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill,
        Margin = Padding.Empty, Visible = false };
    private readonly ComboBox filter = new() { Name = "scaleFilter", DropDownStyle = ComboBoxStyle.DropDownList,
        Width = 140, Anchor = AnchorStyles.Right, AccessibleName = "结果分类" };
    private readonly Label resources = Line();
    private readonly Label[] metrics = new Label[12];
    private readonly Label caption = Line(), stages = Line(), tail = Line(), info = Line(), ioInfo = Line();
    private readonly Label state = Line(), results = Line();
    private readonly ProgressBar progress = new() { Maximum = 10000, Dock = DockStyle.Fill, Margin = Padding.Empty,
        Name = "scaleProgress", AccessibleName = "模拟进度" };
    // Invalidate only queues a repaint. Time Windows actually drawing the result grid separately.
    private sealed class TimedResultGrid : DataGridView
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            using var elapsed = DebugTrace.Measure("ui.grid.paint");
            base.OnPaint(e);
        }
    }

    private readonly DataGridView grid = new TimedResultGrid()
    {
        Name = "scaleGrid", Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackgroundColor = Color.White,
        ReadOnly = true, RowHeadersVisible = false, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        AllowUserToResizeRows = false, AutoGenerateColumns = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
        SelectionMode = DataGridViewSelectionMode.FullRowSelect, MultiSelect = false, VirtualMode = true,
        EnableHeadersVisualStyles = false, GridColor = Color.FromArgb(227, 233, 240), Margin = Padding.Empty,
        CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal, AccessibleName = "当前任务最近的离线模拟结果"
    };

    private void LayoutDashboard()
    {
        Text = "数据校验 · 离线模拟 0.7.2";
        Name = nameof(DashboardForm);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Paper;
        Font = ui;
        ForeColor = Ink;
        ClientSize = new Size(1350, 836);
        MinimumSize = new Size(740, 480);
        AutoScroll = true;
        AutoScrollMinSize = new Size(874, 542);
        Shown += (_, _) =>
        {
            var area = Screen.FromControl(this).WorkingArea;
            if (Width > area.Width || Height > area.Height)
                Bounds = new Rectangle(area.Left, area.Top, Math.Min(Width, area.Width), Math.Min(Height, area.Height));
        };

        var frame = Stack(49, 0);
        frame.MinimumSize = new Size(874, 542);
        frame.Padding = new Padding(12);
        Controls.Add(frame);
        var top = new TableLayoutPanel { Name = "scaleHeader", Dock = DockStyle.Fill,
            RowCount = 1, ColumnCount = 2, BackColor = Color.White,
            Margin = Padding.Empty, Padding = new Padding(14, 3, 10, 3) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        state.Font = bold;
        state.ForeColor = Accent;
        top.Controls.Add(state, 0, 0);
        settingsMenu.Font = ui;
        settingsMenu.Items.AddRange(new ToolStripItem[] { web, capacity });
        settingsButton.ContextMenuStrip = settingsMenu;
        settingsButton.AccessibleDescription = "打开网页访问和容量演示设置";
        void ShowSettings()
        {
            settingsMenu.Show(settingsButton, new Point(settingsButton.Width, settingsButton.Height),
                ToolStripDropDownDirection.BelowLeft);
            web.Select();
        }
        settingsButton.Click += (_, _) => ShowSettings();
        settingsButton.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Down) return;
            e.Handled = e.SuppressKeyPress = true;
            ShowSettings();
        };
        top.Controls.Add(settingsButton, 1, 0);
        frame.Controls.Add(top, 0, 0);
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
            Margin = new Padding(0, 12, 0, 0) };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 292));
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        frame.Controls.Add(content, 0, 1);
        var settings = new Panel { Name = "scaleTaskPane", Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.White, Margin = Padding.Empty };
        var side = Stack(35, 43, 43, 6, 34, 34, 34, 34, 34, 34, 32, 44, 40, 1, 58, 46, 24, 32, 40);
        // A hidden path row takes no space; small windows scroll only this sidebar.
        side.RowStyles[13].SizeType = SizeType.AutoSize;
        side.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        side.AutoSize = true;
        side.Dock = DockStyle.Top;
        side.Padding = new Padding(14, 10, 14, 10);
        settings.Controls.Add(side);
        content.Controls.Add(settings, 0, 0);
        side.Controls.Add(Heading("任务设置"), 0, 0);
        chooseFile.Dock = DockStyle.Fill;
        side.Controls.Add(chooseFile, 0, 1);
        selectedName.Name = "scaleSelected";
        side.Controls.Add(selectedName, 0, 2);
        side.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Paper }, 0, 3);
        speed.Items.AddRange(["实时 ×1", "×100", "×10,000", "×100,000", "最快模拟"]);
        speed.SelectedIndex = 0;
        int y = 4;
        foreach (var (title, control) in new (string, Control)[] { ("模拟并发", parallel),
            ("超时（秒）", timeout), ("最多重试", retry), ("公共头使用次数", headerUses),
            ("设备使用次数", deviceUses), ("虚拟时钟", speed) })
        {
            var row = Across(2);
            var text = Line(title);
            text.ForeColor = Ink;
            row.Controls.Add(text, 0, 0);
            control.AccessibleName = title;
            row.Controls.Add(control, 1, 0);
            side.Controls.Add(row, 0, y++);
        }
        tips.SetToolTip(headerUses, "每次模拟尝试消耗一次公共头配额，耗尽后重新领取。");
        tips.SetToolTip(deviceUses, "每个最终结果消耗一次模拟设备配额，重试沿用当前设备，配额耗尽即退役。");
        side.Controls.Add(prefetch, 0, 10);
        var actions = Across(3);
        int col = 0;
        foreach (var button in new[] { start, pause, stop })
        {
            button.AutoSize = false;
            button.MinimumSize = Size.Empty;
            button.Dock = DockStyle.Fill;
            button.Margin = new Padding(1, 4, 3, 4);
            actions.Controls.Add(button, col++, 0);
        }
        side.Controls.Add(actions, 0, 11);
        info.Name = "scaleInfo";
        ioInfo.Name = "scaleFileProgress";
        var diagnosticActions = new TableLayoutPanel { ColumnCount = 2, RowCount = 1,
            Dock = DockStyle.Fill, Margin = Padding.Empty };
        diagnosticActions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        diagnosticActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        diagnosticActions.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        debugToggle.MinimumSize = Size.Empty;
        debugToggle.Dock = DockStyle.Fill;
        debugToggle.Margin = new Padding(0, 3, 6, 4);
        debugStatus.Name = "scaleDebugState";
        diagnosticActions.Controls.Add(debugToggle, 0, 0);
        diagnosticActions.Controls.Add(debugStatus, 1, 0);
        side.Controls.Add(diagnosticActions, 0, 12);
        debugLocation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        debugLocation.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        debugLocation.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        debugLocation.Controls.Add(debugPath, 0, 0);
        debugLocation.Controls.Add(debugCopy, 1, 0);
        side.Controls.Add(debugLocation, 0, 13);
        side.Controls.Add(info, 0, 14);
        side.Controls.Add(ioInfo, 0, 15);
        clear.Dock = DockStyle.Fill;
        clear.MinimumSize = Size.Empty;
        clear.Margin = new Padding(0, 3, 0, 3);
        tips.SetToolTip(clear, "仅清空当前任务的界面，不删除文件。");
        side.Controls.Add(Line("本实例任务数据库目录"), 0, 16);
        tips.SetToolTip(taskDirectory, "双击选中完整路径，按 Ctrl+C 复制。");
        taskDirectory.DoubleClick += (_, _) => taskDirectory.SelectAll();
        side.Controls.Add(taskDirectory, 0, 17);
        side.Controls.Add(clear, 0, 18);

        var right = Stack(310, 0);
        right.Margin = new Padding(12, 0, 0, 0);
        content.Controls.Add(right, 1, 0);
        var block = Stack(32, 0, 8, 29, 26, 26, 26);
        block.BackColor = Color.White;
        block.Padding = new Padding(16, 12, 16, 10);
        block.Controls.Add(Heading("进度与结果"), 0, 0);
        var counters = Across(6);
        counters.RowCount = 2;
        counters.RowStyles.Clear();
        for (int i = 0; i < 2; i++) counters.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        string[] titles = ["总数", "完成", "剩余", "验证速度（条/秒）", "密码正确", "密码错误", "锁定", "未激活", "双重验证", "不存在", "超时", "其他"];
        for (int i = 0; i < titles.Length; i++)
        {
            var pair = Stack(24, 0);
            pair.Margin = new Padding(2, 1, 1, 1);
            pair.Controls.Add(Line(titles[i]), 0, 0);
            var value = metrics[i] = Line("0");
            value.ForeColor = i switch
            {
                1 => Color.FromArgb(40,100,237), 3 or 4 => Color.FromArgb(18,164,75),
                5 => Color.FromArgb(233,35,44), 6 or 7 => Color.FromArgb(206,112,0),
                10 or 11 => Color.FromArgb(108,119,136), _ => Ink
            };
            value.Name = $"scaleMetric{i}";
            value.Font = number;
            value.TextAlign = ContentAlignment.TopLeft;
            value.AccessibleName = titles[i];
            pair.Controls.Add(value, 0, 1);
            counters.Controls.Add(pair, i % 6, i / 6);
        }
        block.Controls.Add(counters, 0, 1);
        block.Controls.Add(progress, 0, 2);
        block.Controls.Add(caption, 0, 3);
        stages.ForeColor = Accent;
        block.Controls.Add(stages, 0, 4);
        block.Controls.Add(tail, 0, 5);
        block.Controls.Add(resources, 0, 6);
        right.Controls.Add(block, 0, 0);
        var table = Stack(35, 0);
        table.Margin = new Padding(0, 12, 0, 0);
        table.BackColor = Color.White;
        table.Padding = new Padding(16, 7, 16, 12);
        results.Font = bold;
        results.ForeColor = Ink;
        var gridHeader = new TableLayoutPanel { RowCount = 1, ColumnCount = 3, Dock = DockStyle.Fill, Margin = Padding.Empty };
        gridHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        gridHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        gridHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        gridHeader.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        gridHeader.Controls.Add(results, 0, 0);
        filter.Items.AddRange(["全部结果", "密码正确", "密码错误", "未激活", "锁定", "双重验证", "不存在", "超时", "其他"]);
        filter.SelectedIndex = 0;
        gridHeader.Controls.Add(filter, 1, 0);
        export.MinimumSize = new Size(61, 27);
        export.Margin = new Padding(6, 1, 0, 3);
        export.Dock = DockStyle.Fill;
        tips.SetToolTip(export, "导出当前任务的全部已提交行。选择全部时按类打包 ZIP，单个分类保存 TXT。");
        gridHeader.Controls.Add(export, 2, 0);
        table.Controls.Add(gridHeader, 0, 0);
        grid.ColumnHeadersDefaultCellStyle.BackColor = Paper;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = Muted;
        grid.ColumnHeadersHeight = 34;
        grid.RowTemplate.Height = 30;
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(222, 242, 240);
        grid.DefaultCellStyle.SelectionForeColor = Accent;
        grid.ShowCellToolTips = true;
        grid.DefaultCellStyle.Padding = new Padding(6, 0, 0, 0);
        foreach (var (name, width) in new[] { ("#", 80), ("账号", 112), ("密码", 112), ("状态", 82),
            ("验证耗时", 85), ("SRP计算耗时", 106), ("超时次数", 80), ("设备ID（缩略）", 116), ("设备型号", 104), ("OS版本", 96),
            ("使用", 66), ("HTTP", 160), ("业务码", 84), ("阶段", 92), ("原因", 230), ("苹果原始原因", 120), ("超时详情", 285) })
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = name, MinimumWidth = width, FillWeight = width,
                SortMode = DataGridViewColumnSortMode.NotSortable });
        grid.Columns[3].ToolTipText = "悬停在状态上可查看模拟原因。";
        grid.Columns[5].ToolTipText = "离线模拟不执行 SRP。";
        for (int i = 7; i <= 9; i++) grid.Columns[i].ToolTipText = "虚构的设备资料，仅在模拟中显示。";
        grid.Columns[10].ToolTipText = "本行结束时，此模拟设备累计完成的行数。";
        grid.Columns[11].ToolTipText = "只显示本地随机模拟的 503，不产生 HTTP 请求。";
        grid.Columns[12].ToolTipText = "SIM 为本地分类编号。";
        grid.Columns[15].ToolTipText = "没有外部服务原始响应。";
        table.Controls.Add(grid, 0, 1);
        right.Controls.Add(table, 0, 1);
    }

    private static Label Line(string text = "") => new()
    {
        Text = text, ForeColor = Muted, Dock = DockStyle.Fill, Margin = Padding.Empty,
        TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, UseMnemonic = false
    };

    private Label Heading(string title)
    {
        var label = Line(title);
        label.Font = bold;
        label.ForeColor = Ink;
        return label;
    }

    private static Button Action(string name, string text, bool primary = false) => new()
    {
        Name = name, Text = text, Height = 36, AutoSize = true, MinimumSize = new Size(74, 34),
        Cursor = Cursors.Hand, FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false,
        BackColor = primary ? Accent : Color.White, ForeColor = primary ? Color.White : Ink,
        Margin = new Padding(3, 4, 3, 4), Padding = new Padding(2, 0, 2, 0)
    };

    private static NumericUpDown Numeric(string name, int min, int max, int value) =>
        new() { Name = name, Minimum = min, Maximum = max, Value = value, ThousandsSeparator = true,
            Dock = DockStyle.Fill, TextAlign = HorizontalAlignment.Right };

    private static TableLayoutPanel Stack(params int[] heights)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 1,
            RowCount = heights.Length };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var h in heights) panel.RowStyles.Add(h == 0 ? new RowStyle(SizeType.Percent, 100)
                                                            : new RowStyle(SizeType.Absolute, h));
        return panel;
    }

    private static TableLayoutPanel Across(int count)
    {
        var block = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = count, Margin = Padding.Empty };
        for (int i = 0; i < count; i++) block.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / count));
        block.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        return block;
    }
}
