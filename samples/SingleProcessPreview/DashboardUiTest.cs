using System.Diagnostics;
using System.Windows.Forms;

namespace SingleProcessPreview;

// Exercise the packaged dashboard on its STA thread. All data are anonymous virtual rows.
internal static class DashboardUiTest
{
    private static async Task<bool> UntilAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds >= 8500) return false;
            await Task.Delay(45);
        }
        return true;
    }

    internal static int Run()
    {
        using var form = new DashboardForm { ShowInTaskbar = false, Opacity = 0 };
        T Find<T>(string name) where T : Control => (T)form.Controls.Find(name, true).Single();
        int result = 250;
        form.Shown += async (_, _) =>
        {
            Button? stop = null;
            try
            {
                var rows = Find<NumericUpDown>("scaleRows");
                var concurrency = Find<NumericUpDown>("scaleConcurrency");
                var timeout = Find<NumericUpDown>("scaleTimeout");
                var retries = Find<NumericUpDown>("scaleRetries");
                var speed = Find<ComboBox>("scaleSpeed");
                var start = Find<Button>("scaleStart");
                var pause = Find<Button>("scalePause");
                stop = Find<Button>("scaleStop");
                var clear = Find<Button>("scaleClear");
                var preset = Find<Button>("scalePreset");
                var grid = Find<DataGridView>("scaleGrid");
                _ = Find<Button>("scaleIO");
                result = 251;
                if (SimulationView.Current.Total != 0 || grid.Rows.Count != 0 ||
                    !start.Enabled || stop.Enabled || speed.Items.Count < 2) return;

                result = 252;
                rows.Value = 12;
                concurrency.Value = 3;
                timeout.Value = 2;
                retries.Value = 0;
                speed.SelectedIndex = 0;
                start.PerformClick();
                if (start.Enabled || !pause.Enabled || !stop.Enabled) return;
                result = 253;
                if (!await UntilAsync(() => SimulationView.Current is
                    { Total: 12, Active: 3, Concurrency: 3, Completed: 0 })) return;

                result = 254;
                pause.PerformClick();
                if (!await UntilAsync(() => SimulationView.Current.Status.Contains("暂停") && pause.Enabled)) return;
                result = 255;
                var paused = SimulationView.Current;
                // A full attempt would time out during this interval if the clock kept advancing.
                await Task.Delay(3000);
                var held = SimulationView.Current;
                if (!held.Status.Contains("暂停") || held.Completed != paused.Completed ||
                    held.Active != paused.Active || held.TimeoutEvents != paused.TimeoutEvents ||
                    held.Retries != paused.Retries || !stop.Enabled) return;

                result = 256;
                pause.PerformClick();
                if (!await UntilAsync(() => !SimulationView.Current.Status.Contains("暂停") &&
                    SimulationView.Current.Active > 0 && stop.Enabled)) return;
                result = 257;
                stop.PerformClick();
                if (!await UntilAsync(() => start.Enabled && !stop.Enabled && SimulationView.Current.Active == 0)) return;
                result = 258;
                if (SimulationView.Current.Total != 12 || SimulationView.Current.Completed >= 12 || !clear.Enabled) return;
                clear.PerformClick();
                if (!await UntilAsync(() => SimulationView.Current.Total == 0 && grid.Rows.Count == 0)) return;

                result = 259;
                rows.Value = 300;
                concurrency.Value = 16;
                timeout.Value = 1;
                retries.Value = 1;
                speed.SelectedIndex = speed.Items.Count - 1;
                start.PerformClick();
                if (!await UntilAsync(() => start.Enabled && !stop.Enabled && SimulationView.Current.Completed == 300)) return;
                result = 260;
                if (SimulationView.Current is not { Total: 300, Active: 0, Remaining: 0, Concurrency: 16,
                    TimedOut: 300, TimeoutEvents: 600, Retries: 300 }) return;
                result = 261;
                if (!await UntilAsync(() => grid.Rows.Count == 100)) return;
                clear.PerformClick();
                result = 262;
                if (!await UntilAsync(() => grid.Rows.Count == 0 && SimulationView.Current is
                    { Total: 0, Active: 0, Completed: 0, TimedOut: 0, TimeoutEvents: 0, Retries: 0 })) return;
                result = 263;
                preset.PerformClick();
                if (rows.Value != 10_000_000 || !start.Enabled || SimulationView.Current.Total != 0) return;
                result = 0;
            }
            catch (Exception) { /* Return only the checkpoint number. */ }
            finally
            {
                if (stop?.Enabled == true) stop.PerformClick();
                form.Close();
            }
        };
        Application.Run(form);
        return result;
    }
}
