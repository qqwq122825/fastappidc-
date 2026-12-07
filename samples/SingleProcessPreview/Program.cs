using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SingleProcessPreview;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool test = args is ["--self-test"] or ["--self-test", "--report"];
        DirectoryInfo? testDirectory = null;
        PortableStorage? workspace = null;
        try
        {
            try
            {
                // The executable may have been renamed, launched from a shortcut or
                // extracted as a .NET single file. Its image path is the stable owner.
                string executable = Environment.ProcessPath ?? throw new IOException("无法确定 EXE 的实际路径。");
                if (test)
                {
                    testDirectory = Directory.CreateTempSubdirectory("PreviewSelfTest-");
                    executable = Path.Combine(testDirectory.FullName, Path.GetFileName(executable));
                }
                workspace = PortableStorage.StartProcess(executable);
            }
            catch (Exception ex) when (PortableStorage.IsStorageError(ex))
            {
                if (!test) MessageBox.Show(
                    $"无法打开本程序的数据目录。{Environment.NewLine}{Environment.NewLine}{ex.Message}" +
                    $"{Environment.NewLine}{Environment.NewLine}请把 EXE 放在当前账户可写的目录，并检查磁盘空间。",
                    "数据目录不可用", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 920;
            }
            if (args is ["--debug"]) DebugTrace.Start();
            try { return Run(args); }
            finally { DebugTrace.Stop(); }
        }
        finally
        {
            // In production Current keeps the lease alive until the OS tears down
            // this process, including any writer still finishing after a timeout.
            if (test)
            {
                workspace?.Dispose();
                try { testDirectory?.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static int Run(string[] args)
    {
        using (DebugTrace.Measure("startup.winforms")) ApplicationConfiguration.Initialize();
        if (args is ["--self-test"] or ["--self-test", "--report"])
        {
            PreviewLog.Testing = true;
            int storageCheck = PortableStorageChecks.Run();
            if (storageCheck != 0) return storageCheck;
            if (!VerificationSpeed.Check()) return 620;
            if (!CapacityScenario.Check()) return 641;
            if (!VirtualFaultChecks.Check()) return 642;
            using var preview = new PreviewForm();
            preview.CreateControl();
            if (PreviewState.Current.State != "idle") return 9;
            int logs = PreviewLog.SelfTest();
            if (logs != 0) return logs;
            string traceReport = "";
            int trace = Task.Run(() => DebugTraceTests.Run(out traceReport)).GetAwaiter().GetResult();
            if (trace != 0) return trace;
            int memory = Task.Run(MemoryReadTestChecks.Run).GetAwaiter().GetResult();
            if (memory != 0) return memory;
            int cpu = CpuSample.SelfTest(out string cpuReport);
            if (cpu != 0) return cpu;
            int export = Task.Run(ResultExportTests.Run).GetAwaiter().GetResult();
            if (export != 0) return export;
            int sql = Task.Run(StoreChecks.Run).GetAwaiter().GetResult();
            if (sql != 0) return sql;
            int ui = LocalDemoUiTest.Run();
            if (ui != 0) return ui;
            int dashboard = DashboardUiTest.Run();
            if (dashboard != 0) return dashboard;
            int scale = Task.Run(SimulationTests.Run).GetAwaiter().GetResult();
            if (scale != 0) return scale;
            if (args.Length == 2)
            {
                using var stream = new FileStream(Path.Combine(AppContext.BaseDirectory, "benchmark.txt"),
                    FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var report = new StreamWriter(stream);
                report.WriteLine(SimulationTests.Summary);
                report.WriteLine(DashboardUiTest.Summary);
                report.WriteLine(cpuReport);
                report.WriteLine(traceReport);
                report.WriteLine("portable_storage_checked=1 portable_slots_checked=3");
                report.WriteLine("full_export_checks=1 returned_speed_checks=1 capacity_timeline_checks=1 synthetic_fault_outcomes_checked=1");
            }
            int local = Task.Run(LocalDemoTests.RunAsync).GetAwaiter().GetResult();
            return local != 0 ? local : Task.Run(PreviewSelfTest.RunAsync).GetAwaiter().GetResult();
        }

        using var log = PreviewLog.App;
        log.Record(PreviewEvent.Opened);
        DashboardForm form;
        using (DebugTrace.Measure("startup.dashboard")) form = new DashboardForm();
        using (form)
        {
            form.Shown += (_, _) => DebugTrace.Mark("startup.shown");
            try { Application.Run(form); }
            finally
            {
                DebugTrace.Mark("app.loop.exit");
                using (DebugTrace.Measure("app.shutdown.web")) WebAccessDialog.Shutdown();
                log.Record(PreviewEvent.Closed);
            }
        }
        return Environment.ExitCode;
    }
}

// Each screen is a fixed, synthetic example. Selecting a screen only changes the view.
internal sealed class PreviewForm : Form
{
    private enum Screen { Idle, Progress, Stale }
    private static readonly Color Ink = Color.FromArgb(25, 48, 67);
    private static readonly Color Muted = Color.FromArgb(74, 96, 114);
    private static readonly Color Teal = Color.FromArgb(0, 103, 97);
    private static readonly Color Amber = Color.FromArgb(149, 70, 15);
    private readonly Font body = new("Microsoft YaHei UI", 10);
    private readonly Font title = new("Microsoft YaHei UI", 17, FontStyle.Bold);
    private readonly Font number = new("Segoe UI", 22, FontStyle.Bold);
    private readonly Button[] tabs = new Button[3];
    private readonly Label context = TextLabel(Muted);
    private readonly Label heading = TextLabel(Ink);
    private readonly Label description = TextLabel(Muted);
    private readonly Label[] values = [TextLabel(Ink), TextLabel(Ink), TextLabel(Ink)];
    private readonly Label note = TextLabel(Muted);
    private readonly System.Windows.Forms.Timer refresh = new() { Interval = 200 };
    private Screen? selected;
    private LocalDemoForm? localDemo;

    public PreviewForm()
    {
        Text = "本次会话 · 单进程演示";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = body;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(840, 514);
        MinimumSize = new Size(720, 510);
        BackColor = Color.FromArgb(242, 246, 248);

        var layout = Rows(56, 48, 0, 48);
        layout.Padding = new Padding(28, 18, 28, 12);
        Controls.Add(layout);
        var banner = Columns(3);
        banner.Controls.Add(TextLabel(Ink, "本次会话", title), 0, 0);
        var simulator = new Button
        {
            Text = "本地 TXT 模拟", Anchor = AnchorStyles.Right, Size = new Size(158, 36),
            BackColor = Teal, ForeColor = Color.White, FlatStyle = FlatStyle.Flat,
            Margin = Padding.Empty, UseVisualStyleBackColor = false, Cursor = Cursors.Hand
        };
        simulator.FlatAppearance.BorderSize = 0;
        simulator.Click += (_, _) =>
        {
            if (localDemo is { IsDisposed: false })
            {
                if (localDemo.WindowState == FormWindowState.Minimized) localDemo.WindowState = FormWindowState.Normal;
                localDemo.Activate();
                return;
            }
            localDemo = new LocalDemoForm();
            localDemo.Show(this);
        };
        banner.Controls.Add(simulator, 1, 0);
        var web = new Button
        {
            Text = "网页访问…", Anchor = AnchorStyles.Right, Size = new Size(128, 36),
            BackColor = Color.White, ForeColor = Teal, FlatStyle = FlatStyle.Flat,
            Margin = Padding.Empty, UseVisualStyleBackColor = false, Cursor = Cursors.Hand
        };
        web.FlatAppearance.BorderColor = Teal;
        web.Click += (_, _) => WebAccessDialog.ShowFor(this);
        banner.Controls.Add(web, 2, 0);
        layout.Controls.Add(banner, 0, 0);

        var menu = Columns(tabs.Length);
        string[] captions = ["空闲", "示例进度", "状态过期"];
        for (var i = 0; i < tabs.Length; ++i)
        {
            var screen = (Screen)i;
            var tab = new Button
            {
                Text = captions[i], Dock = DockStyle.Fill, FlatStyle = FlatStyle.Flat,
                Margin = new Padding(0, 3, i == tabs.Length - 1 ? 0 : 6, 3),
                Cursor = Cursors.Hand, UseVisualStyleBackColor = false
            };
            tab.FlatAppearance.BorderSize = 0;
            tab.Click += (_, _) => SelectLocalScreen(screen);
            menu.Controls.Add(tab, i, 0);
            tabs[i] = tab;
        }
        layout.Controls.Add(menu, 0, 1);

        var panel = Rows(34, 55, 0, 91);
        panel.BackColor = Color.White;
        panel.Margin = new Padding(0, 17, 0, 0);
        panel.Padding = new Padding(26, 18, 26, 20);
        panel.Controls.Add(context, 0, 0);
        heading.Font = title;
        panel.Controls.Add(heading, 0, 1);
        panel.Controls.Add(description, 0, 2);
        var metrics = Columns(3);
        string[] labels = ["文档总数", "已整理", "剩余"];
        for (var i = 0; i < values.Length; ++i)
        {
            var metric = Rows(30, 0);
            metric.BackColor = BackColor;
            metric.Margin = new Padding(0, 0, i == values.Length - 1 ? 0 : 8, 0);
            metric.Padding = new Padding(14, 6, 14, 6);
            metric.Controls.Add(TextLabel(Muted, labels[i]), 0, 0);
            values[i].Font = number;
            values[i].AccessibleName = labels[i];
            metric.Controls.Add(values[i], 0, 1);
            metrics.Controls.Add(metric, i, 0);
        }
        panel.Controls.Add(metrics, 0, 3);
        layout.Controls.Add(panel, 0, 2);
        layout.Controls.Add(note, 0, 3);
        RefreshScreen();
        refresh.Tick += (_, _) => RefreshScreen();
        Shown += (_, _) => refresh.Start();
        FormClosed += (_, _) => refresh.Stop();
    }

    private void SelectLocalScreen(Screen screen)
    {
        // Only an explicit desktop click publishes a mode.
        string mode = screen switch
        {
            Screen.Idle => "idle",
            Screen.Progress => "sample",
            Screen.Stale => "stale",
            _ => throw new ArgumentOutOfRangeException(nameof(screen))
        };
        if (PreviewState.Current.State != mode) PreviewState.Set(mode);
        RefreshScreen();
    }

    private void RefreshScreen()
    {
        // Rendering a remote selection must never write an older state back.
        Screen? latest = PreviewState.Current.State switch
        {
            "idle" => Screen.Idle,
            "sample" => Screen.Progress,
            "stale" => Screen.Stale,
            _ => null
        };
        if (latest is not Screen screen) return;
        if (screen == selected) return;
        var view = screen switch
        {
            Screen.Idle => ("本次会话   /   空闲", "尚未选择文档",
                "这里可双向切换网页示例视图。离线压测的汇总在网页上方单独显示。",
                "0", "0", "0", "每次打开均从空闲页开始。", Teal),
            Screen.Progress => ("本次会话   /   示例进度", "文档整理示例",
                "静态示例展示一组文档的整理进度，数字不会自动变化。",
                "120", "42", "78", "仅供预览，不会启动实际任务。", Teal),
            Screen.Stale => ("本次会话   /   数据已过期", "当前进度未知",
                "状态已失效，当前计数已隐藏。无法确认文档整理是否仍在进行。",
                "—", "—", "—", "状态过期时，旧数字不能代表当前进度。", Amber),
            _ => throw new ArgumentOutOfRangeException(nameof(screen))
        };
        (context.Text, heading.Text, description.Text, values[0].Text, values[1].Text,
            values[2].Text, note.Text, context.ForeColor) = view;
        for (var i = 0; i < tabs.Length; ++i)
        {
            bool active = i == (int)screen;
            tabs[i].BackColor = active ? Ink : Color.White;
            tabs[i].ForeColor = active ? Color.White : Ink;
            tabs[i].AccessibleDescription = active ? "当前示例" : "切换示例";
        }
        selected = screen;
    }

    private static Label TextLabel(Color color, string text = "", Font? font = null)
    {
        var label = new Label { Text = text, ForeColor = color, Dock = DockStyle.Fill,
            Margin = Padding.Empty, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false };
        if (font is not null) label.Font = font;
        return label;
    }

    private static TableLayoutPanel Rows(params int[] heights)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty,
            ColumnCount = 1, RowCount = heights.Length };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int height in heights)
            panel.RowStyles.Add(height > 0 ? new RowStyle(SizeType.Absolute, height)
                                         : new RowStyle(SizeType.Percent, 100));
        return panel;
    }

    private static TableLayoutPanel Columns(int count)
    {
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty,
            ColumnCount = count, RowCount = 1 };
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (var i = 0; i < count; ++i)
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / count));
        return panel;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) refresh.Dispose();
        base.Dispose(disposing);
        if (disposing) { number.Dispose(); title.Dispose(); body.Dispose(); }
    }
}
