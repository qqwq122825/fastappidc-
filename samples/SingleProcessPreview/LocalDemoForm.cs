using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SingleProcessPreview;

/// <summary>Local synthetic examples only. This form never publishes rows to the browser.</summary>
internal sealed class LocalDemoForm : Form
{
    private const int PreviewLimit = 100;
    private static readonly Color Ink = Color.FromArgb(25, 48, 67);
    private static readonly Color Teal = Color.FromArgb(0, 103, 97);
    private static readonly Color Muted = Color.FromArgb(74, 96, 114);
    private readonly Font body = new("Microsoft YaHei UI", 10F);
    private readonly Font title = new("Microsoft YaHei UI", 16F, FontStyle.Bold);
    private readonly Button open = ActionButton("打开 TXT");
    private readonly Button sample = ActionButton("生成样例 TXT");
    private readonly Button start = ActionButton("开始");
    private readonly Button stop = ActionButton("停止");
    private readonly Button clear = ActionButton("清空");
    private readonly NumericUpDown concurrency = new()
    {
        Minimum = 1, Maximum = 20, Value = 3, Width = 68, AccessibleName = "模拟并发数",
        Margin = new Padding(0, 8, 14, 0), TextAlign = HorizontalAlignment.Center
    };
    private readonly Label message = LineLabel(Muted);
    private readonly Label summary = LineLabel(Ink);
    private readonly Label preview = LineLabel(Muted);
    private readonly ProgressBar progress = new()
    {
        Dock = DockStyle.Fill, Margin = new Padding(0, 2, 0, 2), AccessibleName = "模拟进度"
    };
    private readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill, BackgroundColor = Color.White, BorderStyle = BorderStyle.None,
        ReadOnly = true, RowHeadersVisible = false, AllowUserToAddRows = false,
        AllowUserToDeleteRows = false, AllowUserToResizeRows = false, MultiSelect = false,
        AutoGenerateColumns = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, EnableHeadersVisualStyles = false,
        ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
        CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal, GridColor = Color.FromArgb(223, 232, 237),
        Margin = Padding.Empty, AccessibleName = "模拟数据预览", ClipboardCopyMode = DataGridViewClipboardCopyMode.Disable
    };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 150 };
    private CancellationTokenSource? fileOperation;
    private LocalDemo? demo;
    private string? selectedPath;
    private bool parsing;
    private bool closing;
    private bool CanChoose => !closing && fileOperation is null && demo?.Running != true;

    public LocalDemoForm()
    {
        Name = nameof(LocalDemoForm);
        open.Name = "demoOpen";
        sample.Name = "demoSample";
        concurrency.Name = "demoConcurrency";
        start.Name = "demoStart";
        stop.Name = "demoStop";
        clear.Name = "demoClear";
        grid.Name = "demoGrid";
        summary.Name = "demoSummary";
        progress.Name = "demoProgress";
        preview.Name = "demoPreview";
        message.Name = "demoMessage";
        Text = "本地模拟验证";
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = body;
        BackColor = Color.FromArgb(242, 246, 248);
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(920, 630);
        MinimumSize = new Size(740, 460);
        AutoScroll = true;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(24, 13, 24, 14),
            ColumnCount = 1, RowCount = 9, MinimumSize = new Size(710, 420)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int height in new[] { 44, 36, 50, 34, 34, 13, 38, 0, 35 })
            layout.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 100)
                                             : new RowStyle(SizeType.Absolute, height));
        var caption = LineLabel(Ink);
        caption.Text = "本地模拟验证";
        caption.Font = title;
        var instructions = LineLabel(Teal);
        instructions.Text = "仅支持 demo001----mock001 这类演示数据，每条 3–5 秒，结果随机，未连接登录服务。";
        layout.Controls.Add(caption, 0, 0);
        layout.Controls.Add(instructions, 0, 1);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        var countLabel = new Label
        {
            Text = "并发", AutoSize = true, ForeColor = Ink, Margin = new Padding(8, 11, 7, 0)
        };
        start.BackColor = Teal;
        start.ForeColor = Color.White;
        actions.Controls.AddRange([open, sample, countLabel, concurrency, start, stop, clear]);
        layout.Controls.Add(actions, 0, 2);
        layout.Controls.Add(message, 0, 3);
        layout.Controls.Add(summary, 0, 4);
        layout.Controls.Add(progress, 0, 5);
        layout.Controls.Add(preview, 0, 6);
        foreach (var (name, weight) in new[] { ("序号", 14), ("演示账号", 36), ("状态", 26), ("模拟耗时", 24) })
            grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = name, FillWeight = weight, SortMode = DataGridViewColumnSortMode.NotSortable
            });
        grid.ColumnHeadersDefaultCellStyle.BackColor = Ink;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.White;
        grid.ColumnHeadersDefaultCellStyle.Padding = new Padding(8, 7, 8, 7);
        grid.DefaultCellStyle.Padding = new Padding(8, 0, 8, 0);
        grid.DefaultCellStyle.ForeColor = Ink;
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(224, 243, 239);
        grid.DefaultCellStyle.SelectionForeColor = Teal;
        grid.RowTemplate.Height = Math.Max(32, Font.Height + 12);
        layout.Controls.Add(grid, 0, 7);
        var footer = LineLabel(Muted);
        footer.Text = "只在本窗口展示合成数据。清空或关闭窗口会丢弃本次预览，原始文件保持不变。";
        layout.Controls.Add(footer, 0, 8);
        Controls.Add(layout);

        open.Click += async (_, _) => await ChooseFileAsync(false);
        sample.Click += async (_, _) => await ChooseFileAsync(true);
        start.Click += async (_, _) =>
        {
            if (CanChoose && selectedPath is string path) await UseFileAsync(path, false);
        };
        stop.Click += (_, _) => StopDemo();
        clear.Click += (_, _) => { if (CanChoose) ResetView(); };
        timer.Tick += (_, _) =>
        {
            if (closing || demo is null || !demo.Running) { timer.Stop(); return; }
            demo.Tick();
            Render();
        };
        BindDrop(this);
        ResetView();
    }

    private void BindDrop(Control target)
    {
        target.AllowDrop = true;
        target.DragEnter += (_, e) => e.Effect =
            CanChoose && e.Data?.GetDataPresent(DataFormats.FileDrop) == true &&
            (e.AllowedEffect & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.None;
        target.DragDrop += async (_, e) =>
        {
            if (!CanChoose) return;
            if (e.Data?.GetData(DataFormats.FileDrop) is not string[] { Length: 1 } paths)
            {
                ResetView();
                SetMessage("请一次拖入一个演示 TXT 文件。", true);
                return;
            }
            await LoadDemoAsync(paths[0]);
        };
        foreach (Control child in target.Controls) BindDrop(child);
    }

    private async Task ChooseFileAsync(bool writing)
    {
        if (!CanChoose) return;
        using FileDialog dialog = writing
            ? new SaveFileDialog { Title = "生成样例 TXT，请选择新文件名", FileName = "demo.txt", OverwritePrompt = false }
            : new OpenFileDialog { Title = "选择演示 TXT", CheckFileExists = true, Multiselect = false };
        dialog.Filter = "演示数据 (*.txt)|*.txt";
        dialog.DefaultExt = "txt";
        dialog.AddExtension = true;
        dialog.RestoreDirectory = true;
        if (dialog.ShowDialog(this) != DialogResult.OK || !CanChoose) return;
        if (writing) await UseFileAsync(dialog.FileName, true);
        else await LoadDemoAsync(dialog.FileName);
    }

    // A selection stores only the path. Do not open, stat, count, or cache its contents.
    internal Task LoadDemoAsync(string path)
    {
        if (!CanChoose) return Task.CompletedTask;
        ResetView();
        if (!string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase))
        {
            SetMessage("只支持 .txt 文件。", true);
            return Task.CompletedTask;
        }
        selectedPath = path;
        DebugTrace.Mark("local.selected");
        ShowSelection();
        UpdateActions();
        return Task.CompletedTask;
    }

    private void ShowSelection()
    {
        preview.Text = $"已选择 {Path.GetFileName(selectedPath)}";
        SetMessage("点击“开始”后才会读取、检查文件并自动模拟。");
    }

    private async Task UseFileAsync(string path, bool writing)
    {
        if (!CanChoose) return;
        if (!writing)
        {
            ResetView(keepSelection: true);
            parsing = true;
        }
        using var operation = new CancellationTokenSource();
        fileOperation = operation;
        UpdateActions();
        SetMessage(writing ? "正在生成合成样例…" : "正在读取并检查演示文件…");
        using var activity = writing
            ? DebugTrace.Measure("local.save") : DebugTrace.Measure("local.import");
        try
        {
            if (!string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("只支持 .txt 文件。");
            if (writing)
            {
                await Task.Run(() => LocalDemo.WriteSampleAsync(path, operation.Token), operation.Token);
                if (!closing && !operation.IsCancellationRequested)
                    SetMessage("样例已生成。点击“打开 TXT”选择刚才保存的文件。");
                return;
            }
            var loaded = await LocalDemo.LoadAsync(path, operation.Token);
            if (closing || operation.IsCancellationRequested) return;
            demo = loaded;
            int displayed = Math.Min(loaded.Rows.Count, PreviewLimit);
            using (DebugTrace.Measure("local.grid.populate", displayed))
            {
                for (int i = 0; i < displayed; i++)
                    grid.Rows.Add(i + 1, loaded.Rows[i].Name, loaded.Rows[i].Status, "—");
                grid.ClearSelection();
            }
            using (DebugTrace.Measure("local.start", loaded.Rows.Count)) demo.Start((int)concurrency.Value);
            SetMessage("正在模拟验证。可随时停止。");
            Render();
            timer.Start();
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (IOException ex) when (writing && (ex.HResult & 0xffff) is 80 or 183)
        {
            activity.Fail();
            PreviewLog.App.Record(PreviewEvent.LocalImportError, error: ex);
            if (!closing) SetMessage("同名文件已存在，未覆盖原文件。请另选一个新文件名。", true);
        }
        catch (InvalidDataException ex)
        {
            activity.Fail();
            PreviewLog.App.Record(PreviewEvent.LocalImportError, error: ex);
            // LocalDemo reports only validation rules and physical line numbers.
            if (!closing) SetMessage(ex.Message, true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            activity.Fail();
            PreviewLog.App.Record(PreviewEvent.LocalImportError, error: ex);
            if (closing) return;
            if (!writing) ResetView(keepSelection: true);
            SetMessage(writing ? "样例保存失败。请检查文件名和目录权限。"
                : "未加载文件。请检查 TXT 是否可读，且每行均为规定的演示格式。", true);
        }
        finally
        {
            parsing = false;
            fileOperation = null;
            if (!closing) UpdateActions();
        }
    }

    private void StopDemo()
    {
        if (parsing && fileOperation is not null)
        {
            fileOperation.Cancel();
            stop.Enabled = false;
            SetMessage("已取消文件解析。");
            return;
        }
        if (demo?.Running != true) return;
        timer.Stop();
        using (DebugTrace.Measure("local.stop")) demo.Stop();
        Render();
    }

    private void Render()
    {
        if (demo is null) return;
        int total = demo.Rows.Count;
        string text = $"完成 {demo.Completed:N0} / {total:N0}      运行中 {demo.Active:N0}      模拟正确 {demo.Correct:N0}      模拟错误 {demo.Incorrect:N0}";
        if (summary.Text != text) summary.Text = text;
        if (progress.Maximum != Math.Max(1, total)) progress.Maximum = Math.Max(1, total);
        int done = Math.Clamp(demo.Completed, 0, total);
        if (progress.Value != done) progress.Value = done;
        string hint = total > PreviewLimit ? $"仅预览前 {PreviewLimit} 条，共 {total:N0} 条。统计包含全部记录。" : $"预览全部 {total:N0} 条演示记录";
        if (preview.Text != hint) preview.Text = hint;
        for (int i = 0; i < grid.Rows.Count; ++i)
        {
            var row = demo.Rows[i];
            var cells = grid.Rows[i].Cells;
            if (!Equals(cells[2].Value, row.Status)) cells[2].Value = row.Status;
            string elapsed = row.DelaySeconds > 0 ? $"{row.DelaySeconds} 秒" : "—";
            if (!Equals(cells[3].Value, elapsed)) cells[3].Value = elapsed;
        }
        if (!demo.Running)
        {
            timer.Stop();
            if (demo.Cancelled) SetMessage("已停止本次模拟。");
            else if (total > 0 && done == total) SetMessage("模拟已完成。结果由本地随机生成。");
        }
        UpdateActions();
    }

    private void UpdateActions()
    {
        open.Enabled = sample.Enabled = concurrency.Enabled = CanChoose;
        start.Enabled = clear.Enabled = CanChoose && selectedPath is not null;
        stop.Enabled = !closing && (demo?.Running == true || (parsing && fileOperation?.IsCancellationRequested == false));
    }

    private void ResetView(bool keepSelection = false)
    {
        timer.Stop();
        demo = null;
        if (!keepSelection) selectedPath = null;
        grid.Rows.Clear();
        progress.Value = 0;
        summary.Text = "完成 0 / 0      运行中 0      模拟正确 0      模拟错误 0";
        preview.Text = "暂无演示记录";
        SetMessage("打开或拖入一个演示 TXT 文件，也可以先生成样例。");
        if (selectedPath is not null) ShowSelection();
        UpdateActions();
    }

    private void SetMessage(string text, bool failure = false)
    {
        message.ForeColor = failure ? Color.FromArgb(158, 64, 21) : Muted;
        message.Text = text;
    }

    private static Label LineLabel(Color color) => new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = color,
        Margin = Padding.Empty, UseMnemonic = false, AutoEllipsis = true
    };

    private static Button ActionButton(string caption) => new()
    {
        Text = caption, AutoSize = true, MinimumSize = new Size(76, 36), ForeColor = Ink,
        BackColor = Color.White, UseVisualStyleBackColor = false, FlatStyle = FlatStyle.Flat,
        Margin = new Padding(0, 4, 8, 4), Padding = new Padding(5, 0, 5, 0), Cursor = Cursors.Hand
    };

    protected override void Dispose(bool disposing)
    {
        if (disposing && !closing)
        {
            closing = true;
            timer.Stop();
            timer.Dispose();
            fileOperation?.Cancel();
            if (demo?.Running == true) demo.Stop();
        }
        base.Dispose(disposing);
        if (disposing) { title.Dispose(); body.Dispose(); }
    }
}
