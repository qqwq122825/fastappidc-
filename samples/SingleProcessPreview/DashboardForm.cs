using System.Diagnostics;
using System.Windows.Forms;

namespace SingleProcessPreview;

internal sealed partial class DashboardForm
{
    private static readonly int[] Factors = [1, 100, 10_000, 100_000, 0];
    private readonly Queue<string> finished = new();
    private SimulatedResult[] rows = [];
    private LocalDemoForm? local;
    private PreviewForm? views;
    private CancellationTokenSource? disk;
    private bool simulating, paused, stopping, exitPending, disposed;
    private bool Busy => simulating || disk is not null;

    internal DashboardForm()
    {
        LayoutDashboard();
        grid.CellValueNeeded += (_, e) =>
        {
            if ((uint)e.RowIndex >= (uint)rows.Length) return;
            var r = rows[e.RowIndex];
            e.Value = e.ColumnIndex switch
            {
                0 => $"ROW-{r.Number:00000000}", 1 => r.Outcome,
                2 => r.Retries.ToString(), 3 => $"{r.ElapsedMs / 1000d:F2} 秒", _ => ""
            };
        };
        preset.Click += (_, _) =>
        {
            if (Busy) return;
            amount.Value = 10_000_000;
            parallel.Value = 256;
            retry.Value = 1;
            timeout.Value = 4;
            speed.SelectedIndex = Factors.Length - 1;
            info.Text = "已选千万行。点“开始模拟”测虚拟调度，或点“读写测试”单独测文件。";
        };
        start.Click += async (_, _) => await SimulateAsync();
        stop.Click += (_, _) => RequestStop();
        pause.Click += (_, _) =>
        {
            if (!simulating || stopping) return;
            paused = !paused;
            pause.Text = paused ? "继续" : "暂停";
        };
        clear.Click += (_, _) => { if (!Busy) Reset(); };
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
            finished.Count == 0 ? "本次打开程序后，还没有结束的模拟。" : string.Join(Environment.NewLine, finished.Reverse()),
            "本次历史 · 最近 10 次模拟", MessageBoxButtons.OK, MessageBoxIcon.Information);
        FormClosing += (_, e) =>
        {
            if (!Busy) return;
            e.Cancel = true;
            exitPending = true;
            RequestStop();
        };
        Reset();
    }

    private static void Reveal(Form target)
    {
        if (target.WindowState == FormWindowState.Minimized) target.WindowState = FormWindowState.Normal;
        target.Activate();
    }

    private void Reset()
    {
        SimulationView.Clear();
        finished.Clear();
        Render([]);
        info.Text = "点击开始即可模拟。观察超时可设为 4 秒，重试 1 次。";
        ioInfo.Text = "仅读写内置序号，不打开用户文件。读写测试与模拟任务相互独立。";
        Buttons();
    }

    private void Buttons()
    {
        bool ready = !Busy && !exitPending;
        start.Enabled = amount.Enabled = parallel.Enabled = timeout.Enabled = retry.Enabled =
            speed.Enabled = preset.Enabled = io.Enabled = clear.Enabled = ready;
        stop.Enabled = Busy && !stopping;
        pause.Enabled = simulating && !stopping;
        pause.Text = paused ? "继续" : "暂停";
        history.Enabled = finished.Count > 0;
    }

    private void RequestStop()
    {
        if (!Busy || stopping) return;
        stopping = true;
        disk?.Cancel();
        info.Text = "正在结束本次操作…";
        Buttons();
    }

    private void EndOperation()
    {
        simulating = paused = stopping = false;
        disk = null;
        Buttons();
        if (exitPending) BeginInvoke(new System.Action(Close));
    }

    // Only this loop owns the model. At most one bounded calculation is in flight.
    // UI button handlers set flags; they never read or mutate the worker's queue.
    private async Task SimulateAsync()
    {
        if (Busy || exitPending) return;
        var model = new VirtualSimulation((int)amount.Value, (int)parallel.Value,
            (int)timeout.Value * 1000, (int)retry.Value, Random.Shared.Next());
        int factor = Factors[speed.SelectedIndex];
        simulating = true;
        Buttons();
        info.Text = "每次等待 3–5 个虚拟秒。模拟超时或临时失败后，随机等待再重试。";
        var clock = Stopwatch.StartNew();
        var paint = Stopwatch.StartNew();
        try
        {
            SimulationView.Publish(model, "模拟中");
            Render([]);
            while (!model.Finished && !stopping)
            {
                if (paused)
                {
                    clock.Stop();
                    SimulationView.Publish(model, "已暂停");
                    Render(model.Recent());
                    while (paused && !stopping) await Task.Delay(35);
                    if (stopping) break;
                    clock.Start();
                    SimulationView.Publish(model, "模拟中");
                    Render(model.Recent());
                }

                long until = factor == 0 ? 1_000_000_000_000L : clock.ElapsedMilliseconds * factor;
                await Task.Run(() => model.Advance(until, 100_000));
                if (stopping || paused || model.Finished) continue;
                if (paint.ElapsedMilliseconds >= 180)
                {
                    SimulationView.Publish(model, "模拟中");
                    Render(model.Recent());
                    paint.Restart();
                }
                if (factor != 0) await Task.Delay(40);
                else await Task.Yield();
            }
            if (!model.Finished) model.Stop();
            var message = model.Finished ? "已完成" : "已终止";
            SimulationView.Publish(model, message);
            Render(model.Recent());
            if (finished.Count == 10) finished.Dequeue();
            finished.Enqueue($"{DateTime.Now:HH:mm:ss}  {message}    {model.Completed:N0} / {model.Total:N0}    重试 {model.Retries:N0} 次");
            info.Text = $"{message}。本轮实际用时 {clock.Elapsed.TotalSeconds:F2} 秒（不含暂停）。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            model.Stop();
            SimulationView.Publish(model, "已中断");
            Render(model.Recent());
            info.Text = "模拟已中断，可清空后重试。";
        }
        finally { EndOperation(); }
    }

    private async Task TestDiskAsync()
    {
        if (Busy || exitPending) return;
        using var job = new CancellationTokenSource();
        disk = job;
        Buttons();
        int size = (int)amount.Value;
        info.Text = "正在单独测试临时文件。右侧仍显示上次模拟的统计。";
        ioInfo.Text = "正在准备临时文件…";
        var observer = new Progress<ReadTestProgress>(p =>
        {
            if (disk != job || stopping || IsDisposed) return;
            ioInfo.Text = $"{(p.Reading ? "回读校验" : "写入")}  {p.Rows:N0} / {size:N0} 行  ·  {p.Bytes / 1048576d:F1} MiB";
        });
        try
        {
            var report = await Task.Run(() => SyntheticReadTest.Run(size, observer, job.Token));
            ioInfo.Text = $"已校验 {report.Rows:N0} 行，写入 {report.WriteMs:N0} ms，回读校验 {report.ReadMs:N0} ms。临时文件已删除。";
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { ioInfo.Text = "读写测试已取消。"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { ioInfo.Text = "读写测试未完成，请检查临时目录权限和可用空间。"; }
        finally
        {
            info.Text = "可开始模拟或再次测试。";
            EndOperation();
        }
    }

    private void Render(SimulatedResult[] latest)
    {
        var s = SimulationView.Current;
        state.Text = $"单进程  ·  离线模拟 0.3.0    /    {s.Status}";
        int[] counts = [s.Total, s.Completed, s.Remaining, 0, s.Correct, s.Incorrect, s.Inactive, s.Locked,
            s.TwoFactor, s.Missing, s.TimedOut, s.Other];
        for (int i = 0; i < metrics.Length; i++)
        {
            string value = i == 3 ? (s.Total == 0 ? "—" : s.Rate.ToString("F1")) : counts[i].ToString("N0");
            if (metrics[i].Text != value) metrics[i].Text = value;
        }
        double ratio = s.Total == 0 ? 0 : (double)s.Completed / s.Total;
        progress.Value = (int)(ratio * progress.Maximum);
        caption.Text = s.Total == 0 ? "尚未开始  ·  只显示本次模拟的统计" :
            $"合成序号  ·  {s.Status}  ·  {ratio:P2}  ·  已返回 {s.Completed:N0} 行  ·  虚拟用时 {Duration(s.ElapsedMs)}";
        stages.Text = $"模拟并发 {s.Active}/{s.Concurrency}    设备准备 {s.Preparing}    领取公共头 {s.Headers}    等待返回 {s.Waiting}    等待重试 {s.Backoff}";
        string eta = s.Rate > 0 && s.Status == "模拟中" ? Duration((long)(s.Remaining / s.Rate * 1000)) : "—";
        tail.Text = $"累计重试 {s.Retries:N0} 次    超时事件 {s.TimeoutEvents:N0} 次    最终超时 {s.TimedOut:N0} 行    预计剩余（虚拟） {eta}";
        results.Text = $"当前任务结果    ·    最近 {latest.Length} 行";
        rows = latest;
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
            ui.Dispose();
            bold.Dispose();
            number.Dispose();
        }
    }
}
