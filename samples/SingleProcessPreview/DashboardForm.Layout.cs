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
    private readonly NumericUpDown amount = Numeric("scaleRows", 1, 10_000_000, 120);
    private readonly NumericUpDown parallel = Numeric("scaleConcurrency", 1, 256, 3);
    private readonly NumericUpDown timeout = Numeric("scaleTimeout", 1, 6, 5);
    private readonly NumericUpDown retry = Numeric("scaleRetries", 0, 3, 1);
    private readonly ComboBox speed = new() { Name = "scaleSpeed", DropDownStyle = ComboBoxStyle.DropDownList,
        Dock = DockStyle.Fill, AccessibleName = "虚拟时钟倍率" };
    private readonly Button start = Action("scaleStart", "开始模拟", true);
    private readonly Button pause = Action("scalePause", "暂停");
    private readonly Button stop = Action("scaleStop", "终止任务");
    private readonly Button web = Action("scaleWeb", "网页访问");
    private readonly Button sample = Action("scaleSample", "小样例演示");
    private readonly Button scenes = Action("scaleScenes", "示例视图");
    private readonly Button clear = Action("scaleClear", "清空界面");
    private readonly Button debugToggle = Action("scaleDebug", "开启调试日志");
    private readonly Button debugCopy = new() { Name = "scaleDebugCopy", Text = "复制路径", AutoSize = true,
        Dock = DockStyle.Fill, Margin = new Padding(6, 0, 0, 0), Padding = Padding.Empty,
        FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = Accent, Enabled = false };
    private readonly Label debugStatus = Line("调试日志已关闭");
    private readonly TextBox debugPath = new() { Name = "scaleDebugPath", Dock = DockStyle.Fill,
        ReadOnly = true, AccessibleName = "调试日志文件路径", BorderStyle = BorderStyle.FixedSingle,
        BackColor = Color.White, Margin = new Padding(6, 2, 0, 0), PlaceholderText = "开启后显示日志文件路径，可选中复制" };
    private readonly Button history = Action("scaleHistory", "本次历史");
    private readonly Button preset = Action("scalePreset", "千万行预设");
    private readonly Button io = Action("scaleIO", "读写测试");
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
        CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal, AccessibleName = "最近的匿名模拟结果"
    };

    private void LayoutDashboard()
    {
        Text = "数据校验 · 离线模拟 0.5.0";
        Name = nameof(DashboardForm);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Paper;
        Font = ui;
        ForeColor = Ink;
        ClientSize = new Size(1350, 836);
        MinimumSize = new Size(1010, 655);
        AutoScroll = true;

        var frame = Stack(83, 0);
        frame.MinimumSize = new Size(972, 602);
        frame.Padding = new Padding(12);
        Controls.Add(frame);
        var top = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 2, BackColor = Color.White,
            Margin = Padding.Empty, Padding = new Padding(14, 3, 10, 3) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
        top.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        state.Font = bold;
        state.ForeColor = Accent;
        top.Controls.Add(state, 0, 0);
        var toolbar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        toolbar.Controls.AddRange([sample, cpu, web, scenes, clear, history, debugToggle]);
        top.Controls.Add(toolbar, 1, 0);
        var logStrip = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1,
            Margin = new Padding(0, 1, 0, 2), BackColor = Color.White };
        logStrip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        logStrip.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        logStrip.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        debugStatus.AutoSize = true;
        debugStatus.Name = "scaleDebugState";
        logStrip.Controls.Add(debugStatus, 0, 0);
        logStrip.Controls.Add(debugPath, 1, 0);
        logStrip.Controls.Add(debugCopy, 2, 0);
        top.Controls.Add(logStrip, 0, 1);
        top.SetColumnSpan(logStrip, 2);
        frame.Controls.Add(top, 0, 0);
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
            Margin = new Padding(0, 12, 0, 0) };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 322));
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        frame.Controls.Add(content, 0, 1);
        var settings = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.White, Margin = Padding.Empty };
        var side = Stack(32, 34, 34, 34, 34, 34, 43, 44, 51, 6, 30, 45, 31, 48, 32, 45, 60);
        side.Dock = DockStyle.Top;
        side.Height = 677;
        side.Padding = new Padding(16, 10, 14, 10);
        settings.Controls.Add(side);
        content.Controls.Add(settings, 0, 0);
        side.Controls.Add(Heading("任务设置"), 0, 0);
        speed.Items.AddRange(["实时 ×1", "×100", "×10,000", "×100,000", "最快模拟"]);
        speed.SelectedIndex = 0;
        int y = 1;
        foreach (var (title, control) in new (string, Control)[] { ("合成行数", amount), ("模拟并发", parallel),
            ("超时（秒）", timeout), ("最多重试", retry), ("虚拟时钟", speed) })
        {
            var row = Across(2);
            var text = Line(title);
            text.ForeColor = Ink;
            row.Controls.Add(text, 0, 0);
            control.AccessibleName = title;
            row.Controls.Add(control, 1, 0);
            side.Controls.Add(row, 0, y++);
        }
        preset.Dock = DockStyle.Fill;
        side.Controls.Add(preset, 0, 6);
        var actions = Across(3);
        int col = 0;
        foreach (var button in new[] { start, pause, stop })
        {
            button.AutoSize = false;
            button.Dock = DockStyle.Fill;
            button.Margin = new Padding(1, 4, 3, 4);
            actions.Controls.Add(button, col++, 0);
        }
        side.Controls.Add(actions, 0, 7);
        side.Controls.Add(info, 0, 8);
        side.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Paper }, 0, 9);
        side.Controls.Add(Heading("合成 TXT 文件"), 0, 10);
        var fileRow = Across(2);
        chooseFile.Dock = makeFile.Dock = DockStyle.Fill;
        fileRow.Controls.Add(chooseFile, 0, 0);
        fileRow.Controls.Add(makeFile, 1, 0);
        side.Controls.Add(fileRow, 0, 11);
        side.Controls.Add(prefetch, 0, 12);
        side.Controls.Add(selectedName, 0, 13);
        side.Controls.Add(Line("千万行样例约需 124 MiB 空间。"), 0, 14);
        io.Dock = DockStyle.Fill;
        side.Controls.Add(io, 0, 15);
        ioInfo.Text = "仅读写内置序号，不打开用户文件。此项独立测量读写耗时。";
        side.Controls.Add(ioInfo, 0, 16);

        var right = Stack(380, 0);
        right.Margin = new Padding(12, 0, 0, 0);
        content.Controls.Add(right, 1, 0);
        var block = Stack(32, 0, 8, 29, 26, 26, 26);
        block.BackColor = Color.White;
        block.Padding = new Padding(16, 12, 16, 10);
        block.Controls.Add(Heading("进度与结果"), 0, 0);
        var counters = Across(4);
        counters.RowCount = 3;
        counters.RowStyles.Clear();
        for (int i = 0; i < 3; i++) counters.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / 3));
        string[] titles = ["总数", "已返回", "剩余", "落盘速度（条/秒）", "密码正确", "密码错误", "未激活", "锁定", "双重验证", "不存在", "超时", "其他"];
        for (int i = 0; i < titles.Length; i++)
        {
            var pair = Stack(24, 0);
            pair.Margin = new Padding(6, 3, 2, 3);
            pair.Controls.Add(Line(titles[i]), 0, 0);
            var value = metrics[i] = Line("0");
            value.ForeColor = Ink;
            value.Font = number;
            value.TextAlign = ContentAlignment.TopLeft;
            value.AccessibleName = titles[i];
            pair.Controls.Add(value, 0, 1);
            counters.Controls.Add(pair, i % 4, i / 4);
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
        var gridHeader = Across(2);
        gridHeader.Controls.Add(results, 0, 0);
        filter.Items.AddRange(["全部行", "密码正确", "密码错误", "未激活", "锁定", "双重验证", "不存在", "超时", "其他"]);
        filter.SelectedIndex = 0;
        gridHeader.Controls.Add(filter, 1, 0);
        table.Controls.Add(gridHeader, 0, 0);
        grid.ColumnHeadersDefaultCellStyle.BackColor = Paper;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = Muted;
        grid.ColumnHeadersHeight = 34;
        grid.RowTemplate.Height = 30;
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(222, 242, 240);
        grid.DefaultCellStyle.SelectionForeColor = Accent;
        grid.ShowCellToolTips = true;
        grid.DefaultCellStyle.Padding = new Padding(6, 0, 0, 0);
        foreach (var (name, width) in new[] { ("合成序号", 116), ("模拟结果", 96), ("原因", 151),
            ("模拟设备", 119), ("IP 标签", 72), ("重试", 54), ("虚拟耗时", 87) })
            grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = name, MinimumWidth = width, FillWeight = width,
                SortMode = DataGridViewColumnSortMode.NotSortable });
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
