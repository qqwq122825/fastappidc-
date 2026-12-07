using System.Diagnostics;
using System.Windows.Forms;
using Node.Contracts.Ui;

namespace OfflineTaskUi.Tests;

internal static class Program
{
    internal static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
    private static void PumpUntil(Func<bool> predicate, string message)
    {
        var clock = Stopwatch.StartNew();
        do
        {
            Application.DoEvents();
            if (predicate()) return;
            Thread.Sleep(10);
        } while (clock.Elapsed < TimeSpan.FromSeconds(8));
        throw new TimeoutException(message);
    }
    [STAThread]
    private static int Main()
    {
        try
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using var host = new Form { Width = 1300, Height = 600, ShowInTaskbar = false };
            var fake = new PausedFixture { DesktopThread = Environment.CurrentManagedThreadId };
            using var panel = new TaskPanel(fake, PausedFixture.OwnerA);
            host.Controls.Add(panel);
            host.Show();
            Application.DoEvents();
            T Find<T>(string name) where T : Control => panel.Controls.Find(name, true).OfType<T>().Single();
            var grid = Find<DataGridView>("taskRows");
            var stats = Find<Label>("taskTotals");
            var start = Find<Button>("taskStart");
            Check(!start.Enabled && grid.Columns.Cast<DataGridViewColumn>().Select(c => c.HeaderText).SequenceEqual(
                ["行号","账号","密码","结果分类","耗时(ms)","超时次数","入口切换次数","尝试次数","设备用量(used/max)","原因文案"]), "desktop ten headers and initial state");
            // File does not exist. A UI that tries to open it would fail before our fake starts.
            panel.SelectLocalFile(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".txt"));
            Check(start.Enabled && fake.LastSource == Guid.Empty && fake.Starts == 0, "selection must not read/start");
            start.PerformClick();
            var id = fake.LastRun;
            Check(id != Guid.Empty && fake.Starts == 1 && fake.LastSource != id && stats.Text.Contains("准备中"), "desktop returned while preparing");
            Check(panel.CurrentTaskId == id && panel.AttachTask(id) && !panel.AttachTask(Guid.NewGuid()) &&
                panel.CurrentTaskId == id, "attach a known owned task without losing it on a foreign/missing ID");
            fake.ReleasePreparation(PausedFixture.OwnerA, id);
            PumpUntil(() => grid.RowCount == 1 && stats.Text.Contains("待提交 1"), "desktop result refresh");
            Check(Equals(grid.Rows[0].Cells[1].Value, "demo0001") && Equals(grid.Rows[0].Cells[8].Value, "1/4") &&
                Equals(grid.Rows[0].Cells[9].Value, PausedFixture.Example.Reason), "desktop values");
            Find<Button>("taskPause").PerformClick();
            Check(stats.Text.Contains("已暂停"), "desktop pause");
            Find<Button>("taskCancel").PerformClick();
            Check(stats.Text.Contains("正在收尾") && stats.Text.Contains("已交接 2") && stats.Text.Contains("已提交 1"), "desktop draining");
            fake.FinishDrain(PausedFixture.OwnerA, id);
            PumpUntil(() => stats.Text.Contains("已终止") && stats.Text.Contains("恢复前缀 2"), "desktop final checkpoint");

            ResultCategory[] order = [ResultCategory.All, ResultCategory.Correct, ResultCategory.Incorrect, ResultCategory.Inactive,
                ResultCategory.Locked, ResultCategory.TwoFactor, ResultCategory.Missing, ResultCategory.TimedOut, ResultCategory.Other,
                ResultCategory.Parsed, ResultCategory.Empty, ResultCategory.InvalidUtf8, ResultCategory.TooLong, ResultCategory.Skipped];
            var category = Find<ComboBox>("taskCategory");
            Check(order.Select(x => (int)x).SequenceEqual(Enumerable.Range(0, 14)) && category.Items.Count == 14, "stable result category IDs and desktop filters");
            Check(PausedFixture.Example.Reason == "其他" && PausedFixture.ImportRows[0].Row.Reason == "密码错误" &&
                (new RowView(0, "", "", "未验证", 0, 0, 0, 0, new(0,0), "密码错误+raw")).Reason == "其他", "exact reason allowlist, no prefix matches");
            var importRun = fake.OpenImportFixture(PausedFixture.OwnerA);
            Check(panel.AttachTask(importRun), "attach synthetic import rows");
            var stalled = fake.BlockNextPage(importRun, ResultCategory.Parsed);
            category.SelectedIndex = (int)ResultCategory.Parsed;
            PumpUntil(() => stalled.Started.Task.IsCompletedSuccessfully, "desktop query entered");
            category.SelectedIndex = (int)ResultCategory.Empty;
            PumpUntil(() => stalled.Cancelled.Task.IsCompletedSuccessfully && grid.RowCount == 1 &&
                Equals(grid.Rows[0].Cells[3].Value, "空行"), "desktop filter cancels the old read and shows the new import page");
            Check(panel.AttachTask(id), "restore original desktop task");

            // No DoEvents or WindowsFormsSynchronizationContext continuation may be required
            // for a real HTTP start, pause, cancel, page, or export. Wait on a non-pumping event.
            bool pumpRan = false;
            host.BeginInvoke((Action)(() => pumpRan = true));
            using var httpFinished = new ManualResetEventSlim();
            Exception? httpFailure = null;
            fake.GuardWebThread = true;
            _ = Task.Run(async () =>
            {
                try { await HttpChecks.Run(fake); }
                catch (Exception ex) { httpFailure = ex; }
                finally { httpFinished.Set(); }
            });
            Check(httpFinished.Wait(TimeSpan.FromSeconds(35)), "HTTP requests stalled without a UI pump");
            fake.GuardWebThread = false;
            if (httpFailure != null) throw new InvalidOperationException("HTTP integration", httpFailure);
            Check(!pumpRan, "desktop pump should stay suspended for the entire HTTP test");
            Application.DoEvents();
            Check(pumpRan, "sentinel posted to real desktop window");
            Console.WriteLine("offline_facade_ui=1 web_without_ui_pump=1 prepare_handle=1 owner_isolation=1 row_view_fields=10 drain_checkpoint=1 parse_filters=13 cancellable_page=1 fixed_reason_allowlist=1");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
