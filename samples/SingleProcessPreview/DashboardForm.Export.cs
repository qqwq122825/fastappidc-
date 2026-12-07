namespace SingleProcessPreview;

// Holds the immutable labels for this task, even if another file is selected while
// a download is in progress. No web request supplies database or input paths.
internal sealed class DashboardExport(string database, SyntheticLabels? labels, int category)
{
    internal string FileName => ResultExport.FileName(category);
    internal int Write(string newFile, CancellationToken token, IProgress<int>? scanned = null) =>
        ResultExport.Write(database, labels, category, newFile, token, scanned);
}

internal sealed partial class DashboardForm
{
    private bool exporting;
    private bool CanExport => !Busy && !exitPending && !Disposing && !IsDisposed &&
        LastDatabase != null && SimulationView.Current.Status is "已完成" or "已终止";

    // Capture on the UI thread. The worker gets only this immutable task binding.
    internal DashboardExport? CaptureExport(int category) =>
        (uint)category <= 8 && CanExport ? new(LastDatabase!, activeLabels, category) : null;

    // The reader has one worker and reports by row block. Bound UI posts by wall
    // time on fast disks; reporting must never become a queue of per-block paints.
    private sealed class ExportProgress(IProgress<int> target) : IProgress<int>
    {
        private long last = Environment.TickCount64;
        public void Report(int rows)
        {
            long now = Environment.TickCount64;
            if (now - last < 250) return;
            last = now;
            target.Report(rows);
        }
    }

    private async Task ExportCurrentAsync()
    {
        int category = filter.SelectedIndex;
        var captured = CaptureExport(category);
        if (captured == null) return;
        using var dialog = new SaveFileDialog
        {
            Title = category == 0 ? "按分类导出全部已提交结果" : "导出当前分类的全部已提交结果",
            FileName = captured.FileName, Filter = category == 0 ? "ZIP 压缩文件|*.zip" : "TXT 文本|*.txt",
            DefaultExt = category == 0 ? "zip" : "txt", AddExtension = true,
            CheckPathExists = true, RestoreDirectory = true, OverwritePrompt = false
        };
        // Native dialogs pump messages. A web command may have selected or run a
        // different task while the dialog was open; never export a different task.
        string? before = LastDatabase;
        if (dialog.ShowDialog(this) != DialogResult.OK || !CanExport || LastDatabase != before) return;
        string output = dialog.FileName;
        using var job = new CancellationTokenSource();
        disk = job;
        exporting = true;
        SetPhase("ui.phase.exporting");
        Buttons();
        info.Text = "正在导出数据库里的已提交结果…";
        string previousDetail = ioInfo.Text;
        ioInfo.Text = "从当前任务已提交的结果中读取。";
        var progress = new ExportProgress(new Progress<int>(done =>
        {
            if (disk == job && !stopping && !IsDisposed) ioInfo.Text = $"已扫描 {done:N0} 行…";
        }));
        using var elapsed = DebugTrace.Measure("ui.export");
        try
        {
            int count = await Task.Run(() => captured.Write(output, job.Token, progress));
            info.Text = $"已导出 {count:N0} 条已提交结果。";
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested)
        {
            DebugTrace.Mark("ui.export.cancel");
            info.Text = "导出已取消。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            elapsed.Fail();
            PreviewLog.App.Record(PreviewEvent.SimulationError, error: ex);
            info.Text = "导出失败。请使用新的文件名，并检查磁盘空间和写入权限。";
        }
        finally
        {
            ioInfo.Text = previousDetail;
            exporting = false;
            EndOperation();
        }
    }
}
