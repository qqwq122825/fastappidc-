using System.Diagnostics;
using System.Windows.Forms;

namespace SingleProcessPreview;

internal sealed partial class DashboardForm
{
    private const int RefreshIntervalMs = 1_000;
    private readonly System.Windows.Forms.Timer debugPulse = new() { Interval = 200 };
    private bool changingTrace, lostTrace;
    private string? displayedTracePath;
    private string currentPhase = "ui.phase.idle";
    private IDisposable? closeWait;
    private int lastReturned, lastCommitted;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal string? DebugDirectory { get; set; }
    private int previewCount = -1;
    private VirtualSimulation? previewSource;
    private static readonly int[] Factors = [1, 100, 10_000, 100_000, 0];
    private readonly Button cpu = Action("scaleCpu", "CPU 算例");
    private readonly Queue<string> finished = new();
    private readonly SimulatedResult[][] pages = Enumerable.Range(0, 9)
        .Select(_ => Array.Empty<SimulatedResult>()).ToArray();
    private SimulatedResult[] rows = [];
    private LocalDemoForm? local;
    private PreviewForm? views;
    private CancellationTokenSource? disk;
    private bool simulating, paused, stopping, exitPending, disposed;
    private bool Busy => simulating || disk is not null;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal string ResultDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SingleProcessPreview", "results");
    internal string? LastDatabase { get; private set; }

    internal DashboardForm()
    {
        LayoutDashboard();
        BindFiles();
        BindDebugControls();
        filter.SelectedIndexChanged += (_, _) => ShowPage();
        grid.CellValueNeeded += (_, e) =>
        {
            if ((uint)e.RowIndex >= (uint)rows.Length) return;
            var r = rows[e.RowIndex];
            e.Value = e.ColumnIndex switch
            {
                0 => $"ROW-{r.Number:00000000}", 1 => r.Outcome, 2 => r.Reason,
                3 => $"{(r.FromFixture ? "预置" : "模拟")} {r.DeviceLabel}", 4 => $"IP-{r.RouteLabel:00}",
                5 => r.Retries.ToString(), 6 => $"{r.ElapsedMs / 1000d:F2} 秒", _ => ""
            };
        };
        preset.Click += (_, _) =>
        {
            if (Busy) return;
            ForgetSelection();
            amount.Value = 10_000_000;
            parallel.Value = 256;
            retry.Value = 1;
            timeout.Value = 4;
            speed.SelectedIndex = Factors.Length - 1;
            info.Text = "已选千万行。可直接模拟，或生成文件后再点“开始模拟”。";
            ioInfo.Text = "预设已切回内置序号。样例仅在手动生成时写入文件。";
        };
        start.Click += async (_, _) => await BeginAsync();
        stop.Click += (_, _) => RequestStop();
        pause.Click += (_, _) =>
        {
            if (!simulating || stopping) return;
            paused = !paused;
            DebugTrace.Mark(paused ? "ui.pause.request" : "ui.resume.request");
            pause.Text = paused ? "继续" : "暂停";
            PreviewLog.App.Record(paused ? PreviewEvent.Paused : PreviewEvent.Resumed);
        };
        clear.Click += (_, _) => { if (!Busy) { Reset(); PreviewLog.App.Record(PreviewEvent.Cleared); } };
        cpu.Click += async (_, _) => await TestCpuAsync();
        io.Click += async (_, _) => await TestDiskAsync();
        sample.Click += (_, _) =>
        {
            if (local is not { IsDisposed: false }) { local = new LocalDemoForm(); local.Show(this); }
            else Reveal(local);
        };
        scenes.Click += (_, _) =>
        {
            if (views is not { IsDisposed: false }) { views = new PreviewForm(); views.Show(this); }
            else Reveal(views);
        };
        web.Click += (_, _) => WebAccessDialog.ShowFor(this);
        history.Click += (_, _) => MessageBox.Show(this,
            (finished.Count == 0 ? "本次还没有结束的模拟。" : string.Join(Environment.NewLine, finished.Reverse())) +
            Environment.NewLine + Environment.NewLine + "匿名 SQLite 结果保存在" + Environment.NewLine + ResultDirectory +
            Environment.NewLine + "清空界面不会删除数据库。",
            "本次历史 · 最近 10 次模拟", MessageBoxButtons.OK, MessageBoxIcon.Information);
        FormClosing += (_, e) =>
        {
            DebugTrace.Mark("ui.close.request");
            if (!Busy && !changingTrace) return;
            e.Cancel = true;
            if (!exitPending && DebugTrace.Enabled) closeWait = DebugTrace.Measure("ui.pending.close");
            exitPending = true;
            debugToggle.Enabled = false;
            RequestStop();
        };
        FormClosed += (_, _) =>
        {
            debugPulse.Stop();
            closeWait?.Dispose();
            closeWait = null;
            DebugTrace.Mark("ui.window.closed");
        };
        Reset();
    }

    private void SetPhase(string phase)
    {
        currentPhase = phase;
        DebugTrace.Mark(phase);
    }

    private void TrackProgress(int returned, int committed)
    {
        lastReturned = returned;
        lastCommitted = committed;
        DebugTrace.Progress(returned, committed);
    }

    private void BindDebugControls()
    {
        debugToggle.Click += async (_, _) => await ToggleDebugAsync();
        debugCopy.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(displayedTracePath)) return;
            try { Clipboard.SetText(displayedTracePath); }
            catch (System.Runtime.InteropServices.ExternalException) { debugPath.Focus(); debugPath.SelectAll(); }
        };
        debugPulse.Tick += (_, _) =>
        {
            DebugTrace.UiPulse();
            if (DebugTrace.HasLoss != lostTrace || !DebugTrace.Enabled)
                UpdateDebugControls();
        };
        UpdateDebugControls();
        if (DebugTrace.Enabled) AttachTrace();
    }

    private void AttachTrace()
    {
        DebugTrace.UiPulse();
        DebugTrace.Progress(lastReturned, lastCommitted);
        DebugTrace.Mark("ui.debug.attached");
        DebugTrace.Mark(currentPhase);
        debugPulse.Start();
    }

    private void UpdateDebugControls(string? operationError = null)
    {
        var enabled = DebugTrace.Enabled;
        if (!enabled) debugPulse.Stop();
        lostTrace = DebugTrace.HasLoss;
        debugToggle.Text = enabled ? "关闭调试日志" : "开启调试日志";
        debugToggle.AccessibleDescription = enabled ? "正在记录，点击结束当前日志" : "点击开始新的调试日志";
        if (DebugTrace.CurrentFile is { Length: > 0 } path) displayedTracePath = path;
        debugStatus.Text = operationError ?? (enabled ? (lostTrace ? "调试记录中 · 部分日志未写入" : "调试记录中") :
            displayedTracePath == null ? (lostTrace ? "调试日志未能开启，请检查目录权限" : "调试日志已关闭") :
            lostTrace ? "调试已关闭 · 上次日志不完整" : "调试已关闭 · 上次文件");
        if (debugPath.Text != displayedTracePath) debugPath.Text = displayedTracePath ?? "";
        debugCopy.Enabled = !string.IsNullOrEmpty(displayedTracePath);
    }

    // Creating/flushing diagnostic files may block on disk. Keep the message loop
    // free and serialize toggles. A close request waits only for an in-flight toggle.
    private async Task ToggleDebugAsync()
    {
        if (changingTrace || exitPending || IsDisposed) return;
        changingTrace = true;
        debugToggle.Enabled = false;
        bool opening = !DebugTrace.Enabled, failed = false;
        debugStatus.Text = opening ? "正在开启调试日志…" : "正在结束调试日志…";
        try
        {
            if (opening)
            {
                string? folder = DebugDirectory;
                var path = await Task.Run(() => DebugTrace.Start(folder));
                failed = string.IsNullOrEmpty(path);
                if (!failed && !IsDisposed) AttachTrace();
            }
            else
            {
                DebugTrace.Mark("ui.debug.disable");
                debugPulse.Stop();
                await Task.Run(DebugTrace.Stop);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            failed = true;
        }
        finally
        {
            changingTrace = false;
            if (!IsDisposed)
            {
                UpdateDebugControls(failed ? (opening ? "调试日志未能开启，请检查目录权限" : "调试日志未能正常结束") : null);
                debugToggle.Enabled = !exitPending;
                if (exitPending && !Busy && IsHandleCreated) BeginInvoke(new System.Action(Close));
            }
        }
    }

    private static void Reveal(Form target)
    {
        if (target.WindowState == FormWindowState.Minimized) target.WindowState = FormWindowState.Normal;
        target.Activate();
    }

    private void Reset()
    {
        DebugTrace.Mark("ui.clear");
        finished.Clear();
        filter.SelectedIndex = 0;
        ForgetSelection();
        info.Text = "拖入合成 TXT 后点开始。也可直接按设定的行数模拟。";
        ioInfo.Text = "每个任务单独保存 SQLite。清空界面不删除结果库或源文件。";
    }

    private void Buttons()
    {
        bool ready = !Busy && !exitPending;
        start.Enabled = cpu.Enabled = parallel.Enabled = timeout.Enabled = retry.Enabled =
            speed.Enabled = preset.Enabled = clear.Enabled = chooseFile.Enabled = prefetch.Enabled = ready;
        makeFile.Enabled = amount.Enabled = io.Enabled = ready && samplePath is null;
        stop.Enabled = Busy && !stopping;
        pause.Enabled = simulating && !stopping;
        pause.Text = paused ? "继续" : "暂停";
    }

    private void RequestStop()
    {
        if (!Busy || stopping) return;
        DebugTrace.Mark("ui.stop.request");
        stopping = true;
        disk?.Cancel();
        info.Text = "正在结束本次操作，等待当前批次收尾…";
        Buttons();
    }

    private void EndOperation()
    {
        simulating = paused = stopping = false;
        disk = null;
        Buttons();
        SetPhase("ui.phase.idle");
        if (exitPending && !changingTrace) BeginInvoke(new System.Action(Close));
    }

    // UI takes a consistent model snapshot only between bounded advances. SQLite
    // may still be committing the previous returned results on its single writer.
    private async Task SimulateAsync()
    {
        if (Busy || exitPending) return;
        TrackProgress(0, 0);
        SetPhase("ui.phase.simulating");
        DebugTrace.Mark("ui.run.start", (int)amount.Value);
        var model = new VirtualSimulation((int)amount.Value, (int)parallel.Value,
            (int)timeout.Value * 1000, (int)retry.Value, Random.Shared.Next());
        int factor = Factors[speed.SelectedIndex];
        simulating = true;
        filter.SelectedIndex = 0;
        Buttons();
        info.Text = "每次等待 3–5 个虚拟秒。速度按真实落盘行数和实际运行时间计算。";
        var clock = new Stopwatch();
        var paint = Stopwatch.StartNew();
        SimulationStore? store = null;
        OfflineBatches? batches = null;
        bool firstResult = true;
        void ShowState(string status)
        {
            using (DebugTrace.Measure("ui.snapshot"))
            {
                var committed = (int)(store?.Committed ?? 0);
                TrackProgress(model.Completed, committed);
                SimulationView.Publish(SimulationView.Capture(model, status, committed, clock.ElapsedMilliseconds));
            }
            Render(model);
            paint.Restart();
        }
        LastDatabase = null;
        PreviewLog.App.Record(PreviewEvent.SimulationStarted, model.Total);
        try
        {
            ShowState("模拟中");
            string root = ResultDirectory;
            store = await Task.Run(() => new SimulationStore(root, model.Total));
            LastDatabase = store.FilePath;
            batches = new OfflineBatches(model, store);
            DebugTrace.SetWorkSource(batches.DebugProgress);
            clock.Start();
            while (!model.Finished && !stopping)
            {
                if (paused)
                {
                    using (DebugTrace.Measure("ui.pause.drain")) await batches.DrainAsync();
                    SetPhase("ui.phase.paused");
                    clock.Stop();
                    ShowState("已暂停");
                    while (paused && !stopping) await Task.Delay(35);
                    if (stopping) break;
                    clock.Start();
                    SetPhase("ui.phase.simulating");
                    ShowState("模拟中");
                }
                long until = factor == 0 ? 1_000_000_000_000L : clock.ElapsedMilliseconds * factor;
                using (DebugTrace.Measure("ui.await.batch")) await batches.AdvanceAsync(until);
                TrackProgress(model.Completed, (int)store.Committed);
                if (firstResult && model.Completed > 0)
                {
                    DebugTrace.Mark("ui.first.result", model.Completed);
                    firstResult = false;
                }
                if (stopping || paused || model.Finished) continue;
                if (paint.ElapsedMilliseconds >= RefreshIntervalMs) ShowState("模拟中");
                if (factor != 0) await Task.Delay(40);
                else await Task.Yield();
            }
            if (!model.Finished) model.Stop();
            stopping = true;
            Buttons();
            SetPhase("ui.phase.draining");
            ShowState("正在收尾");
            await batches.DrainAsync();
            var message = model.Finished ? "已完成" : "已终止";
            if (store.Committed != model.Completed) throw new InvalidDataException();
            await Task.Run(() => store.Finish(model.Finished));
            clock.Stop();
            ShowState(message);
            DebugTrace.Mark(model.Finished ? "ui.run.finished" : "ui.run.stopped", model.Completed);
            if (finished.Count == 10) finished.Dequeue();
            finished.Enqueue($"{DateTime.Now:HH:mm:ss}  {message}    {model.Completed:N0} / {model.Total:N0}    {Path.GetFileName(store.FilePath)}");
            PreviewLog.App.Record(model.Finished ? PreviewEvent.Completed : PreviewEvent.Stopped, model.Total, model.Completed);
            info.Text = $"{message}。实际用时 {clock.Elapsed.TotalSeconds:F2} 秒（不含暂停）。";
            ioInfo.Text = $"SQLite 已提交 {store.Committed:N0} 行。点“本次历史”查看保存路径。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            if (batches != null)
                try { await batches.DrainAsync(); } catch (Exception) { /* Keep the original failure. */ }
            int safe = (int)(store?.Committed ?? 0);
            model.Stop();
            TrackProgress(model.Completed, safe);
            DebugTrace.Mark("ui.run.error", safe);
            SimulationView.Failed(SimulationView.Capture(model, "写入中断", safe, clock.ElapsedMilliseconds));
            Render(null);
            PreviewLog.App.Record(PreviewEvent.SimulationError, model.Total, safe, ex);
            info.Text = "写入中断。未提交的结果没有落盘。请检查磁盘空间和权限。";
            ioInfo.Text = $"SQLite 已确认提交 {safe:N0} 行。";
        }
        finally
        {
            DebugTrace.SetWorkSource(null);
            try { if (store is not null) await Task.Run(store.Dispose); }
            catch (Exception ex)
            {
                PreviewLog.App.Record(PreviewEvent.SimulationError, error: ex);
                info.Text = "关闭结果库时发生错误，请检查错误日志。";
            }
            EndOperation();
        }
    }

    private async Task TestCpuAsync()
    {
        if (Busy || exitPending) return;
        using var job = new CancellationTokenSource();
        disk = job;
        Buttons();
        SetPhase("ui.phase.cpu");
        using var elapsed = DebugTrace.Measure("ui.cpu");
        info.Text = "正在比较固定数值算例的串行与并行时间。";
        try
        {
            var r = await Task.Run(() => CpuSample.Run(job.Token));
            ioInfo.Text = $"素数 {r.Value:N0} 个 · 串行 {r.SerialMs} ms · 并行 {r.ParallelMs} ms · 并行上限 {r.Workers}";
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { ioInfo.Text = "CPU 算例已取消。"; DebugTrace.Mark("ui.cpu.cancel"); }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        { elapsed.Fail(); ioInfo.Text = "CPU 算例未完成。"; PreviewLog.App.Record(PreviewEvent.SimulationError, error: ex); }
        finally { info.Text = "CPU 算例与虚拟任务彼此独立。"; EndOperation(); }
    }

    private async Task TestDiskAsync()
    {
        if (Busy || exitPending) return;
        using var job = new CancellationTokenSource();
        disk = job;
        Buttons();
        int size = (int)amount.Value;
        bool automatic = prefetch.Checked;
        SetPhase("ui.phase.disk");
        using var elapsed = DebugTrace.Measure("ui.disk", size);
        PreviewLog.App.Record(PreviewEvent.FileTestStarted, size);
        info.Text = "正在单独测试临时文件。右侧保留上次模拟的统计。";
        ioInfo.Text = "正在准备临时文件…";
        var observer = ObserveFile(job);
        try
        {
            var report = await Task.Run(() => SyntheticReadTest.Run(size, observer, job.Token, automatic));
            ioInfo.Text = $"{(report.WholeFile ? "整块预读" : "分块读取")} {report.Rows:N0} 行，写入 {report.WriteMs:N0} ms，回读校验 {report.ReadMs:N0} ms。";
            PreviewLog.App.Record(PreviewEvent.FileTestFinished, size, report.Rows);
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested)
        { DebugTrace.Mark("ui.disk.cancel"); ioInfo.Text = "读写测试已取消。"; PreviewLog.App.Record(PreviewEvent.FileTestCancelled); }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            elapsed.Fail();
            ioInfo.Text = "读写测试未完成，请检查临时目录权限和可用空间。";
            PreviewLog.App.Record(PreviewEvent.FileTestError, error: ex);
        }
        finally
        {
            info.Text = "可开始模拟或再次测试。";
            EndOperation();
        }
    }

    private void Render(VirtualSimulation? model)
    {
        using var elapsed = DebugTrace.Measure("ui.render");
        var s = SimulationView.Current;
        state.Text = $"单进程  ·  离线模拟 0.5.0    /    {s.Status}" + (PreviewLog.App.HasLoss ? "  ·  日志未完整写入" : "");
        int[] counts = [s.Total, s.Completed, s.Remaining, 0, s.Correct, s.Incorrect, s.Inactive, s.Locked,
            s.TwoFactor, s.Missing, s.TimedOut, s.Other];
        for (int i = 0; i < metrics.Length; i++)
        {
            string value = i == 3 ? (s.Total == 0 ? "—" : s.Rate.ToString("F1")) : counts[i].ToString("N0");
            if (metrics[i].Text != value) metrics[i].Text = value;
        }
        double ratio = s.Total == 0 ? 0 : (double)s.Committed / s.Total;
        progress.Value = (int)(ratio * progress.Maximum);
        caption.Text = s.Total == 0 ? (s.Status == "空闲" ? "尚未开始  ·  只显示本次模拟的统计" : s.Status) :
            $"匿名模拟  ·  {s.Status}  ·  已提交 {ratio:P2}  ·  已返回 {s.Completed:N0}  ·  SQLite 已提交 {s.Committed:N0}  ·  未提交 {s.Pending:N0}";
        stages.Text = $"模拟并发 {s.Active}/{s.Concurrency}    设备准备 {s.Preparing}    领取公共头 {s.Headers}    等待返回 {s.Waiting}    等待重试 {s.Backoff}";
        string eta = s.Rate > 0 && s.Status == "模拟中" ? Duration((long)((s.Remaining + s.Pending) / s.Rate * 1000)) : "—";
        tail.Text = $"累计重试 {s.Retries:N0} 次    超时事件 {s.TimeoutEvents:N0} 次    最终超时 {s.TimedOut:N0} 行    预计剩余（实际） {eta}   虚拟用时 {Duration(s.ElapsedMs)}";
        resources.Text = model is null ? "设备和 IP 仅为演示标签，不连接外部服务。" :
            $"演示设备标签    预置 {model.FixtureLabels}    新建 {model.GeneratedLabels:N0}    退役 {model.RetiredLabels:N0}    ·    IP 和设备均为虚拟标签";
        // Outcome previews only change on a committed completion or a new run.
        if (previewSource != model || previewCount != s.Completed)
        {
            using var copy = DebugTrace.Measure("ui.copy.previews");
            for (int i = 0; i < pages.Length; i++) pages[i] = model?.Recent(i) ?? [];
            previewSource = model;
            previewCount = s.Completed;
            ShowPage();
        }
    }

    private void ShowPage()
    {
        using var elapsed = DebugTrace.Measure("ui.grid");
        rows = pages[Math.Max(filter.SelectedIndex, 0)];
        results.Text = $"当前任务结果    ·    最近 {rows.Length} 行";
        if (grid.RowCount != rows.Length) grid.RowCount = rows.Length;
        grid.Invalidate();
    }

    private static string Duration(long ms)
    {
        var elapsed = TimeSpan.FromMilliseconds(ms);
        return $"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && !disposed)
        {
            disposed = true;
            debugPulse.Dispose();
            closeWait?.Dispose();
            closeWait = null;
            ui.Dispose();
            bold.Dispose();
            number.Dispose();
        }
    }
}
