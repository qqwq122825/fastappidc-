using System.Windows.Forms;

namespace SingleProcessPreview;

internal sealed partial class DashboardForm
{
    private readonly Button chooseFile = Action("scaleChoose", "选择 TXT");
    private readonly CheckBox prefetch = new()
    {
        Name = "scaleAuto", Text = "按可用内存自动预读", Checked = true,
        Dock = DockStyle.Fill, AutoSize = false, Margin = Padding.Empty
    };
    private readonly Label selectedName = Line();
    private string? samplePath;
    private int parsedRows;
    // Current task only. The packed index also supports full export after the
    // database closes, without rereading a source file that may have changed.
    private SyntheticLabels? activeLabels;
    private WebUploadFile? ownedUpload;

    private void BindFiles()
    {
        chooseFile.Click += (_, _) =>
        {
            if (Busy) return;
            using var dialog = new OpenFileDialog
            {
                Title = "选择合成 TXT 或连续序号样例", Filter = "离线模拟文件 (*.txt)|*.txt",
                RestoreDirectory = true, Multiselect = false, CheckFileExists = true
            };
            if (dialog.ShowDialog(this) == DialogResult.OK) SelectSample(dialog.FileName);
        };
        EnableDrop(this);
    }

    private void EnableDrop(Control parent)
    {
        parent.AllowDrop = true;
        parent.DragEnter += (_, e) => e.Effect =
            !Busy && e.Data?.GetDataPresent(DataFormats.FileDrop) == true &&
            (e.AllowedEffect & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy : DragDropEffects.None;
        parent.DragDrop += (_, e) =>
        {
            if (Busy) return;
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths) SelectSample(paths[0]);
            else
            {
                ForgetSelection();
                info.Text = "请一次只拖入一个合成 TXT 文件。";
            }
        };
        foreach (Control child in parent.Controls) EnableDrop(child);
    }

    private void ForgetSelection()
    {
        LeaveDesktopLookup(clearInput: true);
        previewCount = -1;
        ReleaseUpload();
        samplePath = null;
        LastDatabase = null;
        parsedRows = 0;
        activeLabels = null;
        ioInfo.Text = "";
        selectedName.Text = "可将 demo001----mock001 格式的 TXT 拖到窗口。";
        SimulationView.Clear();
        TrackProgress(0, 0);
        Render(null);
        Buttons();
    }

    // Selection only stores a string. File existence, size, format and contents
    // are inspected exclusively by the explicit Start action on a worker thread.
    internal void SelectSample(string path)
    {
        if (Busy || exitPending) return;
        using var select = DebugTrace.Measure("file.selection");
        ForgetSelection();
        if (!string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase))
        {
            info.Text = "请选择扩展名为 .txt 的合成样例。";
            return;
        }
        samplePath = path;
        selectedName.Text = "已选  ·  " + Path.GetFileName(path);
        info.Text = "尚未读取。点“开始任务”后解析文件，成功后自动运行。";
        ioInfo.Text = "行数以文件解析结果为准。";
        Buttons();
    }

    private IProgress<ReadTestProgress> ObserveFile(CancellationTokenSource source) =>
        new Progress<ReadTestProgress>(p =>
        {
            if (disk != source || stopping || IsDisposed) return;
            ioInfo.Text = $"{(p.Reading ? "正在解析" : "正在生成")}  {p.Rows:N0} 行  ·  {p.Bytes / 1048576d:F1} MiB";
        });

    private async Task BeginAsync()
    {
        if (Busy || exitPending) return;
        if (samplePath is not string path) return;
        LeaveDesktopLookup(clearInput: true);
        previewCount = -1;
        parsedRows = 0;
        activeLabels = null;
        LastDatabase = null;
        using var job = new CancellationTokenSource();
        disk = job;
        Buttons();
        TrackProgress(0, 0);
        SetPhase("ui.phase.parsing");
        SimulationView.Parsing();
        Render(null);
        info.Text = "正在解析所选样例，成功后开始模拟。";
        ioInfo.Text = "正在读取所选文件…";
        bool automatic = prefetch.Checked;
        var observer = ObserveFile(job);
        bool valid = false;
        var parsing = DebugTrace.Measure("ui.file.parse");
        PreviewLog.App.Record(PreviewEvent.FileTestStarted);
        try
        {
            var report = await Task.Run(() => SyntheticReadTest.CheckSample(path, observer, job.Token, automatic));
            job.Token.ThrowIfCancellationRequested();
            parsedRows = report.Rows;
            activeLabels = report.Labels;
            ioInfo.Text = $"{report.Rows:N0} 行已校验  ·  {(report.WholeFile ? "整块预读" : "分块读取")}  ·  {report.ReadMs:N0} ms";
            PreviewLog.App.Record(PreviewEvent.FileTestFinished, report.Rows, report.Rows);
            valid = true;
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested)
        {
            DebugTrace.Mark("ui.parse.cancel");
            info.Text = "解析已终止。未启动模拟。";
            ioInfo.Text = "再次开始会重新读取。";
            PreviewLog.App.Record(PreviewEvent.FileTestCancelled);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            parsing.Fail();
            info.Text = ex is InvalidDataException ? ex.Message : "解析失败。请用 demo001----mock001 或生成的序号样例。";
            ioInfo.Text = "请检查本地文件是否存在、可读且内容完整。";
            PreviewLog.App.Record(PreviewEvent.LocalImportError, error: ex);
        }
        finally
        {
            parsing.Dispose();
            if (!valid) { parsedRows = 0; activeLabels = null; SimulationView.Clear(); Render(null); }
            EndOperation();
        }
        if (valid && !exitPending) await SimulateAsync();
    }
}
