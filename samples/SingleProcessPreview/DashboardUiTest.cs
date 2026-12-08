using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Windows.Forms;

namespace SingleProcessPreview;

// Exercise the packaged dashboard on its STA thread. All data are anonymous virtual rows.
internal static class DashboardUiTest
{
    private const int FullSize = 10_000_000;
    internal static string Summary { get; private set; } = "";

    private static bool CountsAgree(SimulationView view) =>
        view.Committed >= 0 && view.Committed <= view.Completed && view.Completed <= view.Total &&
        view.Pending == view.Completed - view.Committed && view.Remaining == view.Total - view.Completed &&
        view.Completed == view.Correct + view.Incorrect + view.Inactive + view.Locked + view.TwoFactor +
            view.Missing + view.TimedOut + view.Other;

    private readonly record struct Evidence(int Samples, long SqlRows, bool ReachedEnd,
        bool HasRender, bool HasParse, bool HasCompute, long Bytes);

    private static Evidence ReadTraceEvidence(string path)
    {
        int samples = 0;
        long rows = 0, bytes = 0;
        bool reachedEnd = false, render = false, parse = false, compute = false;
        foreach (string file in new[] { path + ".1", path })
        {
            if (!File.Exists(file)) continue;
            bytes += new FileInfo(file).Length;
            foreach (string line in File.ReadLines(file))
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.GetProperty("type").GetString() == "sample") samples++;
                if (root.GetProperty("type").GetString() == "session_stop" &&
                    root.GetProperty("returned").GetInt32() == FullSize &&
                    root.GetProperty("committed").GetInt32() == FullSize) reachedEnd = true;
                if (!root.TryGetProperty("stages", out var spans)) continue;
                foreach (var stage in spans.EnumerateArray())
                    switch (stage.GetProperty("stage").GetString())
                    {
                        case "sqlite.commit": rows += stage.GetProperty("units").GetInt64(); break;
                        case "ui.render": render = true; break;
                        case "file.parse.pairs": parse = true; break;
                        case "batch.compute": compute = true; break;
                    }
            }
        }
        return new(samples, rows, reachedEnd, render, parse, compute, bytes);
    }

    private static (int Rows, long Bytes, long WallMs) CheckFullExport(DashboardExport source, string target, long[] perGroup)
    {
        var wall = Stopwatch.StartNew();
        int count = source.Write(target, CancellationToken.None);
        wall.Stop();
        if (count != FullSize) throw new InvalidDataException();
        using var zip = ZipFile.OpenRead(target);
        if (zip.Entries.Count != 8) throw new InvalidDataException();
        byte[] block = new byte[65536];
        long verified = 0;
        for (int i = 0; i < perGroup.Length; i++)
        {
            var entry = zip.GetEntry(ResultExport.FileName(i + 1)) ?? throw new InvalidDataException();
            long lines = 0;
            using var data = entry.Open();
            int length;
            while ((length = data.Read(block, 0, block.Length)) > 0)
                for (int j = 0; j < length; j++) if (block[j] == 10) lines++;
            if (lines != perGroup[i]) throw new InvalidDataException();
            verified += lines;
        }
        if (verified != FullSize) throw new InvalidDataException();
        return (count, new FileInfo(target).Length, wall.ElapsedMilliseconds);
    }

    private static bool Filtered(DataGridView grid, string outcome) =>
        grid.Rows.Count == 100 && grid.Rows.Cast<DataGridViewRow>().All(row =>
            Equals(row.Cells[3].Value, outcome));

    private static string DatabasePath(DashboardForm form)
    {
        var path = form.LastDatabase;
        var root = Path.GetFullPath(form.ResultDirectory) + Path.DirectorySeparatorChar;
        if (path is null || !Path.IsPathFullyQualified(path) ||
            !Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new InvalidDataException("Missing test database.");
        return path;
    }

    private static long WriteFullPairFixture(string path)
    {
        // A real 10M-line file in the user's separator format, with fixed synthetic labels.
        ReadOnlySpan<byte> row = "demo001----mock001\n"u8;
        const int blockSize = 4096;
        var block = new byte[blockSize * row.Length];
        for (int i = 0; i < blockSize; i++) row.CopyTo(block.AsSpan(i * row.Length));
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        for (int i = 0; i < FullSize; i += blockSize)
            stream.Write(block.AsSpan(0, Math.Min(blockSize, FullSize - i) * row.Length));
        stream.Flush(true);
        return stream.Length;
    }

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

    private static IEnumerable<Control> Descendants(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            yield return child;
            foreach (var next in Descendants(child)) yield return next;
        }
    }

    // Verify the visible hierarchy on a shown window, including the right edge of
    // the header. No clipboard reads or writes are necessary to check copy state.
    private static bool HasCurrentTaskLayout(DashboardForm form)
    {
        Control Get(string name) => form.Controls.Find(name, true).Single();
        var header = Get("scaleHeader");
        var sidebar = Get("scaleTaskPane");
        var settings = (Button)Get("scaleSettings");
        var headerChildren = Descendants(header).ToArray();
        var location = Get("scaleDebugLocation");
        var headerRect = header.RectangleToScreen(header.ClientRectangle);
        var settingsRect = settings.RectangleToScreen(settings.ClientRectangle);
        return Descendants(form).All(c => c.Name != "scaleHistory" && !c.Text.Contains("本次历史", StringComparison.Ordinal))
            && settings.Text == "设置" && settings.Visible && settings.Enabled
            && headerChildren.OfType<ButtonBase>().SequenceEqual(new ButtonBase[] { settings })
            && !headerChildren.OfType<TextBoxBase>().Any() && !headerChildren.OfType<LinkLabel>().Any()
            && headerRect.Contains(settingsRect) && settingsRect.Left >= headerRect.Left + headerRect.Width / 2
            && sidebar.Contains(Get("scaleStart")) && sidebar.Contains(Get("scaleClear"))
            && sidebar.Contains(Get("scaleDebug")) && sidebar.Contains(Get("scaleDebugState"))
            && sidebar.Contains(location) && location.Contains(Get("scaleDebugPath")) && location.Contains(Get("scaleDebugCopy"))
            && Get("scaleTaskDirectory") is TextBox { ReadOnly: true, Enabled: true } taskDirectory
            && sidebar.Contains(taskDirectory) && !location.Contains(taskDirectory) && taskDirectory.Text == form.ResultDirectory
            && !sidebar.Contains(settings);
    }

    internal static int Run()
    {
        Summary = "";
        using var form = new DashboardForm { ShowInTaskbar = false, Opacity = 0 };
        T Find<T>(string name) where T : Control => (T)form.Controls.Find(name, true).Single();
        int result = 250;
        form.Shown += async (_, _) =>
        {
            DirectoryInfo? temp = null;
            Button? stop = null;
            try
            {
                result = 320;
                if (!string.Equals(form.ResultDirectory, PortableStorage.Current.TasksPath,
                    StringComparison.OrdinalIgnoreCase) || Find<TextBox>("scaleTaskDirectory").Text != form.ResultDirectory) return;
                temp = Directory.CreateTempSubdirectory("PreviewDashboard-");
                form.ResultDirectory = temp.CreateSubdirectory("DB").FullName;
                string traceDir = Path.Combine(temp.FullName, "trace");
                form.DebugDirectory = traceDir;
                var traceToggle = Find<Button>("scaleDebug");
                var tracePathBox = Find<TextBox>("scaleDebugPath");
                var traceLocation = Find<Control>("scaleDebugLocation");
                var traceCopy = Find<Button>("scaleDebugCopy");
                if (DebugTrace.Enabled || Directory.Exists(traceDir)) return;
                result = 901;
                if (!HasCurrentTaskLayout(form) || !traceToggle.Visible || traceLocation.Visible ||
                    tracePathBox.Visible || traceCopy.Visible || traceCopy.Enabled || tracePathBox.TextLength != 0) return;
                result = 904;
                var originalSize = form.Size;
                try
                {
                    form.Size = form.MinimumSize;
                    if (!HasCurrentTaskLayout(form)) return;
                }
                finally { form.Size = originalSize; }
                int isolated = await PortableSqliteChecks.RunAsync(form);
                if (isolated != 0) { result = isolated; return; }
                result = 250;
                var concurrency = Find<NumericUpDown>("scaleConcurrency");
                var timeout = Find<NumericUpDown>("scaleTimeout");
                var retries = Find<NumericUpDown>("scaleRetries");
                var speed = Find<ComboBox>("scaleSpeed");
                var start = Find<Button>("scaleStart");
                var pause = Find<Button>("scalePause");
                stop = Find<Button>("scaleStop");
                var clear = Find<Button>("scaleClear");
                var grid = Find<DataGridView>("scaleGrid");
                var filter = Find<ComboBox>("scaleFilter");
                var headerUses = Find<NumericUpDown>("scaleHeaderUses");
                var deviceUses = Find<NumericUpDown>("scaleDeviceUses");
                result = 251;
                if (SimulationView.Current.Total != 0 || grid.Rows.Count != 0 ||
                    start.Enabled || stop.Enabled || speed.Items.Count < 2 || headerUses.Value != 5 || deviceUses.Value != 29) return;
                var web = await DashboardWebTest.Open(form);
                await using var webSession = web;
                int columnCount = await web.ValidateColumnsAndCapacity(form, grid);
                await web.UploadFirst(12);
                if (!start.Enabled || SimulationView.Current.Total != 0 || grid.RowCount != 0) return;

                result = 252;
                concurrency.Value = 3;
                timeout.Value = 2;
                retries.Value = 0;
                speed.SelectedIndex = 0;
                start.PerformClick();
                if (start.Enabled || !stop.Enabled) return;
                result = 253;
                if (!await UntilAsync(() => SimulationView.Current is
                    { Total: 12, Active: 3, Concurrency: 3, Completed: 0 })) return;

                // The toggle must work while the simulated run owns the task controls.
                result = 550;
                traceToggle.PerformClick();
                if (!await UntilAsync(() => DebugTrace.Enabled && traceToggle.Enabled &&
                    tracePathBox.Text == DebugTrace.CurrentFile)) return;
                var liveTrace = DebugTrace.CurrentFile;
                if (liveTrace is null || !File.Exists(liveTrace)) return;
                result = 902;
                if (!traceLocation.Visible || !tracePathBox.Visible || !tracePathBox.ReadOnly ||
                    !traceCopy.Visible || !traceCopy.Enabled || !HasCurrentTaskLayout(form)) return;
                traceToggle.PerformClick();
                if (!await UntilAsync(() => !DebugTrace.Enabled && traceToggle.Enabled) ||
                    tracePathBox.Text != liveTrace || !traceLocation.Visible || !traceCopy.Enabled) return;
                result = 254;
                // Pause after output exists, so draining a writer at pause is testable.
                if (!await UntilAsync(() => SimulationView.Current is { Active: > 0, Completed: > 0 } &&
                    pause.Enabled)) return;
                pause.PerformClick();
                if (!await UntilAsync(() => SimulationView.Current.Status == "已暂停" && pause.Enabled)) return;
                result = 255;
                var paused = SimulationView.Current;
                if (!CountsAgree(paused) || paused.Pending != 0 || paused.Committed != paused.Completed || paused.Rate != 0) return;
                await web.Paused();
                // A full attempt would time out during this interval if the clock kept advancing.
                await Task.Delay(3000);
                var held = SimulationView.Current;
                if (!CountsAgree(held) || held.Pending != 0 || held.Committed != paused.Committed ||
                    held.Status != "已暂停" || held.Completed != paused.Completed ||
                    held.Active != paused.Active || held.TimeoutEvents != paused.TimeoutEvents ||
                    held.Retries != paused.Retries || !stop.Enabled) return;

                result = 256;
                await web.Command("resume");
                if (!await UntilAsync(() => !SimulationView.Current.Status.Contains("暂停") &&
                    SimulationView.Current is { Active: > 0 } nowRunning && nowRunning.Completed > paused.Completed && stop.Enabled)) return;
                result = 257;
                stop.PerformClick();
                if (!await UntilAsync(() => start.Enabled && !stop.Enabled && SimulationView.Current.Active == 0)) return;
                result = 258;
                if (SimulationView.Current is not { Total: 12, Pending: 0 } || !CountsAgree(SimulationView.Current) ||
                    SimulationView.Current.Completed >= 12 || !clear.Enabled) return;
                result = 321;
                var stoppedFile = DatabasePath(form);
                var stopped = await Task.Run(() => SimulationStore.Inspect(stoppedFile));
                if (stopped.State != 2 || stopped.Count != SimulationView.Current.Committed ||
                    stopped.Count == 0 || stopped.DistinctNumbers != stopped.Count) return;
                result = 258;
                clear.PerformClick();
                if (!await UntilAsync(() => SimulationView.Current.Total == 0 && grid.Rows.Count == 0)) return;

                result = 259;
                await web.UploadAndStart(300);
                if (!await UntilAsync(() => start.Enabled && !stop.Enabled && SimulationView.Current.Completed == 300)) return;
                result = 260;
                if (SimulationView.Current is not { Total: 300, Committed: 300, Pending: 0, Active: 0, Remaining: 0, Concurrency: 16,
                    TimedOut: 300, TimeoutEvents: 600, Retries: 300 }) return;
                result = 261;
                if (!await UntilAsync(() => grid.Rows.Count == 100) || filter.Items.Count != 9) return;
                filter.SelectedIndex = 1;
                if (!await UntilAsync(() => grid.Rows.Count == 0)) return;
                filter.SelectedIndex = 7;
                if (!await UntilAsync(() => Filtered(grid, "超时"))) return;
                int sharedRows = await web.VerifyTimeoutRows(grid);
                int exportedRows = await web.VerifyDesktopLookupAndExports(form, grid, filter);
                await Task.Run(() => DashboardWebTest.VerifyDesktopLookupStore(Path.Combine(temp.FullName, "lookup-db")));
                filter.SelectedIndex = 0;
                await web.Command("clear");
                result = 262;
                if (!await UntilAsync(() => grid.Rows.Count == 0 && SimulationView.Current is
                    { Total: 0, Active: 0, Completed: 0, Committed: 0, Pending: 0, TimedOut: 0, TimeoutEvents: 0, Retries: 0 })) return;
                result = 263;
                if (start.Enabled || SimulationView.Current.Total != 0) return;
                // Choosing a local path records a selection only. Read the new fixture on Start.
                result = 264;
                string path = Path.Combine(temp.FullName, "selection.txt");
                form.SelectSample(path);
                if (File.Exists(path) || !start.Enabled || stop.Enabled ||
                    SimulationView.Current.Total != 0 || grid.Rows.Count != 0) return;
                await Task.Run(() => SyntheticReadTest.SaveSample(path, 17, null, CancellationToken.None));
                result = 265;
                start.PerformClick();
                if (!await UntilAsync(() => start.Enabled && !stop.Enabled &&
                    SimulationView.Current is { Total: 17, Completed: 17, Committed: 17, Pending: 0, Active: 0 }) || grid.Rows.Count != 17) return;

                // Keep the selection valid at drop time, then break the contents before
                // Start. Stale in-memory counts and a cached parse must not survive.
                result = 266;
                form.SelectSample(path);
                if (!start.Enabled || grid.Rows.Count != 0 || SimulationView.Current.Total != 0) return;
                await File.WriteAllTextAsync(path, "ROW-00000001\nROW-00000003\n");
                start.PerformClick();
                if (!await UntilAsync(() => start.Enabled && !stop.Enabled) || grid.Rows.Count != 0 ||
                    SimulationView.Current is not { Total: 0, Completed: 0, Active: 0 }) return;
                result = 267;
                File.Delete(path);
                form.SelectSample(path);
                if (!start.Enabled) return;
                start.PerformClick();
                if (!await UntilAsync(() => start.Enabled && !stop.Enabled) ||
                    SimulationView.Current.Total != 0 || grid.Rows.Count != 0) return;

                // A hand-written synthetic TXT follows the same parse -> run -> commit path.
                result = 322;
                string demo = Path.Combine(temp.FullName, "manual.txt");
                await File.WriteAllTextAsync(demo, "demo001----mock001\ndemo002----mock002");
                form.SelectSample(demo);
                if (!start.Enabled || grid.Rows.Count != 0 || SimulationView.Current.Total != 0) return;
                speed.SelectedIndex = speed.Items.Count - 1;
                start.PerformClick();
                if (!await UntilAsync(() => start.Enabled && !stop.Enabled &&
                    SimulationView.Current is { Total: 2, Completed: 2, Committed: 2, Pending: 0, Active: 0 }) || grid.Rows.Count != 2) return;
                result = 323;
                var demoFile = DatabasePath(form);
                var small = await Task.Run(() => SimulationStore.Inspect(demoFile));
                if (small.Count != 2 || small.DistinctNumbers != 2 || small.State != 1) return;

                // Ordinary runs remain random. Self-test runs use a fixed seed to exercise
                // both distinct faults in one real result grid, with no network or timeouts.
                result = 726;
                string faultFile = Path.Combine(temp.FullName, "fault-rows.txt");
                await Task.Run(() => SyntheticReadTest.SaveSample(faultFile, 4096, null, CancellationToken.None));
                form.SelectSample(faultFile);
                timeout.Value = 6;
                retries.Value = 0;
                concurrency.Value = 16;
                speed.SelectedIndex = speed.Items.Count - 1;
                start.PerformClick();
                if (!await UntilAsync(() => start.Enabled && !stop.Enabled &&
                    SimulationView.Current is { Total: 4096, Committed: 4096, FinalIngressFaultRows: > 0, Final503Rows: > 0 })) return;
                // Changing the next run's quota must not relabel completed rows, even on a first category read.
                int faultQuota = (int)deviceUses.Value;
                deviceUses.Value = faultQuota + 1;
                filter.SelectedIndex = 8;
                if (!await UntilAsync(() => Filtered(grid, "其他"))) return;
                var faultRows = await web.VerifyFaultRows(grid, DatabasePath(form), faultQuota);
                deviceUses.Value = faultQuota;

                result = 268;
                clear.PerformClick();
                // The actual dropped TXT determines the ten-million-row task size.
                concurrency.Value = 256;
                timeout.Value = 4;
                retries.Value = 1;
                speed.SelectedIndex = speed.Items.Count - 1;
                var inputBytes = await Task.Run(() => WriteFullPairFixture(path));
                if (inputBytes != 190_000_000L) return;
                form.SelectSample(path);
                if (!start.Enabled || grid.Rows.Count != 0 || SimulationView.Current.Total != 0) return;

                // Cancel on the same UI turn, before an asynchronous read can publish its result.
                result = 269;
                start.PerformClick();
                if (start.Enabled || !stop.Enabled || SimulationView.Current.Status != "解析中") return;
                stop.PerformClick();
                if (!await UntilAsync(() => start.Enabled && !stop.Enabled) ||
                    SimulationView.Current is not { Completed: 0, Committed: 0, Pending: 0, Active: 0 } || grid.Rows.Count != 0) return;

                // Run the full desktop path with the actual generated file. Delays post
                // back to the same WinForms synchronization context as the buttons.
                result = 270;
                form.SelectSample(path);
                result = 551;
                traceToggle.PerformClick();
                if (!await UntilAsync(() => DebugTrace.Enabled && traceToggle.Enabled &&
                    tracePathBox.Text == DebugTrace.CurrentFile)) return;
                var wholeRunTrace = DebugTrace.CurrentFile;
                if (wholeRunTrace is null || !File.Exists(wholeRunTrace) || wholeRunTrace == liveTrace) return;
                result = 270;
                int thread = Environment.CurrentManagedThreadId;
                int heartbeats = 0, lastCount = 0, lastCommitted = 0, peakPending = 0, observedUpdates = 0;
                SimulationView? lastRunView = null;
                long lastBeat = 0, maxGap = 0;
                var elapsed = Stopwatch.StartNew();
                start.PerformClick();
                if (start.Enabled || !stop.Enabled || SimulationView.Current.Status != "解析中") return;
                while (!start.Enabled)
                {
                    await Task.Delay(60);
                    long now = elapsed.ElapsedMilliseconds;
                    if (now >= 150_000 || Environment.CurrentManagedThreadId != thread) return;
                    maxGap = Math.Max(maxGap, now - lastBeat);
                    lastBeat = now;
                    if (start.Enabled) break;
                    heartbeats++;
                    var tick = SimulationView.Current;
                    if (!CountsAgree(tick) || tick.Completed < lastCount || tick.Completed > FullSize ||
                        tick.Committed < lastCommitted ||
                        ((tick.Status is "解析中" or "模拟中") && !stop.Enabled)) return;
                    lastCount = tick.Completed;
                    lastCommitted = tick.Committed;
                    peakPending = Math.Max(peakPending, tick.Pending);
                    if (tick.Status == "模拟中" && !ReferenceEquals(tick, lastRunView))
                    {
                        lastRunView = tick;
                        observedUpdates++;
                    }
                }
                elapsed.Stop();
                result = 271;
                if (heartbeats < 3 || observedUpdates < 1 || observedUpdates > 1 + elapsed.ElapsedMilliseconds / 1000 ||
                    maxGap > 8500 || stop.Enabled ||
                    SimulationView.Current is not { Total: FullSize, Completed: FullSize, Committed: FullSize, Pending: 0, Remaining: 0,
                        Active: 0, Concurrency: 256 } || grid.Rows.Count != 100) return;

                result = 272;
                var done = SimulationView.Current;
                int[] counts = [done.Correct, done.Incorrect, done.Inactive, done.Locked, done.TwoFactor,
                    done.Missing, done.TimedOut, done.Other];
                if (!CountsAgree(done) || done.Committed < lastCommitted || counts.Sum() != FullSize || counts.Any(n => n < 100)) return;
                result = 324;
                var fullFile = DatabasePath(form);
                var persisted = await Task.Run(() => SimulationStore.Inspect(fullFile));
                var inDatabase = await Task.Run(() => SimulationStore.InspectCategories(fullFile));
                if (!counts.Select(n => (long)n).SequenceEqual(inDatabase)) return;
                result = 727;
                var detail = await Task.Run(() => SimulationStore.InspectDetails(fullFile));
                if (detail.Rows != FullSize || detail.KnownDeviceRows != FullSize || detail.MaxDeviceUses != (int)deviceUses.Value ||
                    detail.Retries != done.Retries || detail.TimeoutEvents != done.TimeoutEvents || detail.FinalTimeouts != done.TimedOut ||
                    detail.Unavailable503Events != done.Unavailable503Events || detail.Final503s != done.Final503Rows ||
                    detail.IngressFaultEvents != done.IngressFaultEvents || detail.FinalIngressFaults != done.FinalIngressFaultRows ||
                    detail.Final503s <= 0 || detail.FinalIngressFaults <= 0 || detail.Final503s + detail.FinalIngressFaults > done.Other) return;
                await web.VerifyFaultSummary(done);
                result = 638;
                var capturedExport = form.CaptureExport(0);
                if (capturedExport is null) return;
                string zipPath = Path.Combine(temp.FullName, "full.zip");
                var bigZip = await Task.Run(() => CheckFullExport(capturedExport, zipPath, inDatabase));
                result = 324;
                long databaseBytes = new FileInfo(fullFile).Length;
                if (persisted.Count != FullSize || persisted.DistinctNumbers != FullSize ||
                    persisted.State != 1 || databaseBytes <= 0) return;
                string[] outcomes = ["密码正确", "密码错误", "未激活", "锁定", "双重验证", "不存在", "超时", "其他"];
                result = 273;
                for (int index = 0; index < outcomes.Length; index++)
                {
                    filter.SelectedIndex = index + 1;
                    if (!await UntilAsync(() => Filtered(grid, outcomes[index])) ||
                        SimulationView.Current != done) return;
                }
                // Verify that the packaged GUI produced the file the operator sees.
                result = 552;
                traceToggle.PerformClick();
                if (!await UntilAsync(() => !DebugTrace.Enabled && traceToggle.Enabled) ||
                    DebugTrace.HasLoss || tracePathBox.Text != wholeRunTrace) return;
                var evidence = await Task.Run(() => ReadTraceEvidence(wholeRunTrace));
                if (evidence.Samples < 1 || evidence.SqlRows != FullSize || !evidence.ReachedEnd ||
                    !evidence.HasRender || !evidence.HasParse || !evidence.HasCompute) return;
                result = 274;
                filter.SelectedIndex = 0;
                clear.PerformClick();
                if (!await UntilAsync(() => grid.Rows.Count == 0 && SimulationView.Current.Total == 0) ||
                    !File.Exists(path) || !File.Exists(fullFile) || form.LastDatabase != null || form.CaptureExport(0) != null) return;
                await web.Logout();
                // Reopen against the just-completed SQLite history while that old DB is held exclusively.
                // Leave the result folder and the ten-million-row input in place during one full UI refresh.
                result = 637;
                using (var heldHistory = new FileStream(fullFile, FileMode.Open, FileAccess.Read, FileShare.None))
                using (var reopened = new DashboardForm { ResultDirectory = form.ResultDirectory, ShowInTaskbar = false, Opacity = 0 })
                {
                    reopened.Show(form);
                    await Task.Delay(1150);
                    if (SimulationView.Current is not { Total: 0, Completed: 0, Committed: 0, Active: 0 } ||
                        reopened.Controls.Find("scaleGrid", true).OfType<DataGridView>().Single().RowCount != 0 ||
                        reopened.Controls.Find("scaleStart", true).OfType<Button>().Single().Enabled) return;
                    result = 903;
                    if (!HasCurrentTaskLayout(reopened) || reopened.LastDatabase != null ||
                        reopened.CaptureExport(0) != null || reopened.Controls.Find("scaleDebugLocation", true).Single().Visible) return;
                    reopened.Close();
                }
                result = 275;
                temp.Delete(true);
                temp = null;
                Summary = FormattableString.Invariant($"synthetic_gui_rows={done.Completed} gui_input_bytes={inputBytes} gui_wall_ms={elapsed.ElapsedMilliseconds} sampled_peak_pending={peakPending} final_pending={done.Pending} gui_progress_snapshots={observedUpdates} gui_heartbeat_count={heartbeats} gui_max_heartbeat_gap_ms={maxGap} gui_categories={outcomes.Length} gui_rows_per_category=100")
                    + FormattableString.Invariant($" sqlite_categories_match=8 sqlite_rows={persisted.Count} sqlite_unique={persisted.DistinctNumbers} sqlite_state={persisted.State} sqlite_bytes={databaseBytes}");
                Summary += FormattableString.Invariant($" debug_gui_enabled=1 debug_gui_samples={evidence.Samples} debug_gui_commit_rows={evidence.SqlRows} debug_gui_bytes={evidence.Bytes}");
                Summary += FormattableString.Invariant($" zip_verified_rows={bigZip.Rows} zip_bytes={bigZip.Bytes} zip_wall_ms={bigZip.WallMs} web_upload_rows={300} web_gui_filtered_rows={sharedRows} web_export_rows={exportedRows} web_shared_control=1 web_bad_upload_preserved=1 web_upload_exclusive=1 web_cookie_login=1 web_port_conflict_rejected=1 gui_idle_reopen_with_history=1");
                Summary += FormattableString.Invariant($" grid_columns={columnCount} row_view_contract=1 web_capacity_points=5 visible_final_503={faultRows.Unavailable} visible_final_ingress={faultRows.Ingress} sqlite_detail_rows={detail.Rows} sqlite_503_events={detail.Unavailable503Events} sqlite_final_503={detail.Final503s} sqlite_ingress_events={detail.IngressFaultEvents} sqlite_final_ingress={detail.FinalIngressFaults}");
                Summary += " desktop_exact_lookup=1 header_actions=1 left_debug=1 history_ui=0 portable_sqlite_instances=3 portable_sqlite_dbs=4 portable_sqlite_idle_restart=1";
                result = 0;
            }
            catch (DashboardWebTest.Failure issue) { result = issue.Code; }
            catch (Exception) { /* Return only the checkpoint number. */ }
            finally
            {
                if (stop?.Enabled == true)
                {
                    stop.PerformClick();
                    await UntilAsync(() => Find<Button>("scaleStart").Enabled);
                }
                DebugTrace.Stop();
                try { temp?.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                form.Close();
            }
        };
        Application.Run(form);
        return result;
    }
}
