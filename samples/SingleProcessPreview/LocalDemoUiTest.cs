using System.Diagnostics;
using System.Windows.Forms;

namespace SingleProcessPreview;

// Run the actual form with a UI message loop and its real timer in the packaged EXE.
internal static class LocalDemoUiTest
{
    private static async Task<bool> UntilAsync(Func<bool> condition, int timeout = 4000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds >= timeout) return false;
            await Task.Delay(35);
        }
        return true;
    }

    internal static int Run()
    {
        using var form = new LocalDemoForm { ShowInTaskbar = false, Opacity = 0 };
        T Find<T>(string name) where T : Control => (T)form.Controls.Find(name, true).Single();
        int result = 91;
        form.Shown += async (_, _) =>
        {
            DirectoryInfo? temp = null;
            try
            {
                temp = Directory.CreateTempSubdirectory("PreviewUi-");
                string file = Path.Combine(temp.FullName, "demo.txt");
                var grid = Find<DataGridView>("demoGrid");
                var start = Find<Button>("demoStart");
                var stop = Find<Button>("demoStop");
                var clear = Find<Button>("demoClear");
                var slots = Find<NumericUpDown>("demoConcurrency");
                var progress = Find<ProgressBar>("demoProgress");
                var message = Find<Label>("demoMessage");
                var hint = Find<Label>("demoPreview");
                if (grid.Rows.Count != 0 || start.Enabled || stop.Enabled || slots.Value != 3) return;

                // The file does not even exist yet. Selection can only store its name.
                result = 92;
                await form.LoadDemoAsync(file);
                if (grid.Rows.Count != 0 || !start.Enabled || !clear.Enabled || progress.Value != 0 ||
                    !hint.Text.Contains("demo.txt") || hint.Text.Contains(temp.FullName)) return;
                await LocalDemo.WriteSampleAsync(file, CancellationToken.None);
                result = 93;
                start.PerformClick();
                if (!await UntilAsync(() => grid.Rows.Count == 12 && stop.Enabled) ||
                    slots.Enabled || clear.Enabled || start.Enabled || (string?)grid.Rows[0].Cells[1].Value != "demo001" ||
                    grid.Rows.Cast<DataGridViewRow>().Count(r => (string?)r.Cells[2].Value == "模拟中") != 3) return;
                result = 94;
                stop.PerformClick();
                if (!start.Enabled || !slots.Enabled || stop.Enabled) return;

                // Re-starting must re-open the same path and must not run a stale previous selection.
                result = 95;
                await File.WriteAllTextAsync(file, "demo1----mock1\ninvalid");
                start.PerformClick();
                if (!await UntilAsync(() => start.Enabled) || grid.Rows.Count != 0 || stop.Enabled ||
                    progress.Value != 0 || !message.Text.Contains("第 2 行")) return;
                result = 96;
                await form.LoadDemoAsync(file);
                if (grid.Rows.Count != 0 || !start.Enabled || message.Text.Contains("第 2 行")) return;
                File.Delete(file);
                await LocalDemo.WriteSampleAsync(file, CancellationToken.None);
                slots.Value = 12;
                var clock = Stopwatch.StartNew();
                start.PerformClick();
                if (!await UntilAsync(() => start.Enabled, 10000) || clock.ElapsedMilliseconds < 3000 ||
                    grid.Rows.Count != 12 || progress.Value != 12 || progress.Maximum != 12 ||
                    stop.Enabled || grid.Rows.Cast<DataGridViewRow>().Any(
                        r => (string?)r.Cells[2].Value is not ("模拟密码正确" or "模拟密码错误"))) return;

                result = 97;
                await form.LoadDemoAsync(file);
                if (!start.Enabled || !clear.Enabled || grid.Rows.Count != 0 || progress.Value != 0 ||
                    !Find<Label>("demoSummary").Text.Contains("完成 0 / 0")) return;
                clear.PerformClick();
                if (grid.Rows.Count != 0 || progress.Value != 0 || start.Enabled || clear.Enabled ||
                    hint.Text.Contains("demo.txt") || !File.Exists(file)) return;
                result = 98;
                temp.Delete(true);
                temp = null;
                result = 0;
            }
            catch (Exception) { /* Return the failing checkpoint without exposing input. */ }
            finally
            {
                try { temp?.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                form.Close();
            }
        };
        Application.Run(form);
        return result;
    }
}
