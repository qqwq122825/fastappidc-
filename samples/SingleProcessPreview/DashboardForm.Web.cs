namespace SingleProcessPreview;

internal sealed partial class DashboardForm
{
    // These entry points run on the same WinForms thread as the desktop buttons.
    // Neither the HTTP listener nor JavaScript receives a path or supplies file names.
    internal WebTaskState GetWebState(int category)
    {
        if ((uint)category >= (uint)pages.Length) throw new ArgumentOutOfRangeException(nameof(category));
        bool ready = !Busy && !exitPending && !IsDisposed && !Disposing;
        return new WebTaskState(samplePath == null ? "none" : ownedUpload == null ? "desktop" : "upload",
            parsedRows, (int)parallel.Value, (int)timeout.Value, (int)retry.Value, speed.SelectedIndex,
            prefetch.Checked, ready && samplePath != null, simulating && !paused && !stopping && !exitPending,
            simulating && paused && !stopping && !exitPending, Busy && !exporting && !stopping && !exitPending, ready,
            PreviewRows(category))
            { HeaderUses = (int)headerUses.Value, DeviceUses = (int)deviceUses.Value, CanExport = this.CanExport };
    }

    internal bool ApplyWebCommand(WebTaskCommand command)
    {
        if (exitPending || Disposing || IsDisposed) return false;
        switch (command.Action)
        {
            case "start" when !Busy && samplePath != null:
                if (command.Concurrency is < 1 or > 256 || command.TimeoutSeconds is < 1 or > 6 ||
                    command.Retries is < 0 or > 3 || (uint)command.Speed >= (uint)Factors.Length ||
                    command.HeaderUses is < 1 or > 1000 || command.DeviceUses is < 1 or > 1000) return false;
                parallel.Value = command.Concurrency;
                timeout.Value = command.TimeoutSeconds;
                retry.Value = command.Retries;
                speed.SelectedIndex = command.Speed;
                prefetch.Checked = command.AutoPrefetch;
                headerUses.Value = command.HeaderUses;
                deviceUses.Value = command.DeviceUses;
                // Source size comes exclusively from the parser. A start acknowledgment
                // covers accepting that selection, not finishing a long-running job.
                _ = BeginAsync();
                return true;
            case "pause" when simulating && !paused && !stopping: SetPause(true); return true;
            case "resume" when simulating && paused && !stopping: SetPause(false); return true;
            case "stop" when Busy && !exporting && !stopping: RequestStop(); return true;
            case "clear" when !Busy: ClearIfReady(); return true;
            default: return false;
        }
    }

    internal bool AcceptWebUpload(WebUploadFile sample)
    {
        if (exitPending || Busy || Disposing || IsDisposed ||
            !string.Equals(Path.GetExtension(sample.Path), ".txt", StringComparison.OrdinalIgnoreCase)) return false;
        SelectSample(sample.Path);
        ownedUpload = sample;
        selectedName.Text = "已选  ·  网页上传的合成 TXT";
        return true;
    }

    private void ReleaseUpload()
    {
        if (ownedUpload is not {} upload) return;
        ownedUpload = null;
        // An antivirus scanner or a slow disk must not block clearing the panel.
        _ = Task.Run(() =>
        {
            try { upload.Dispose(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { DebugTrace.Mark("file.upload.cleanup.error"); }
        });
    }

    // Each category is formatted at most once for a published snapshot, regardless
    // of the number of clients polling it. The arrays are never modified thereafter.
    private WebTaskRow[] PreviewRows(int category)
    {
        if (formattedPages[category] is {} cached) return cached;
        var source = pages[category];
        if (source.Length == 0) return formattedPages[category] = [];
        var items = new WebTaskRow[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            var row = source[i];
            int device = row.DeviceLabel;
            string reason = row.Unavailable503Count > 0
                ? $"{row.Reason} · 本行模拟 503 共 {row.Unavailable503Count} 次" : row.Reason;
            if (row.IngressFaultCount > 0) reason += $" · 本行入口故障 {row.IngressFaultCount} 次";
            string timeoutDetail = row.TimeoutCount == 0 ? "—" :
                $"模拟超时 {row.TimeoutCount} 次 · 本行共重试 {row.Retries} 次 · 最终分类为{row.Outcome}";
            items[i] = new WebTaskRow(row.Number, activeLabels?.Account(row.Number) ?? $"demo{row.Number:D8}",
                activeLabels?.Password(row.Number) ?? $"mock{row.Number:D8}", row.Outcome, reason, row.Retries,
                row.ElapsedMs, device, row.RouteLabel)
            {
                TimeoutCount = row.TimeoutCount, DeviceId = $"D-{device:X6}",
                DeviceModel = $"模拟设备 {(device - 1) % 4 + 1:00}", OsVersion = $"模拟 OS {(device - 1) % 3 + 1}.0",
                UseCount = row.DeviceUseCount, Stage = "模拟完成", TimeoutDetail = timeoutDetail,
                BusinessCode = SimulatedCode(row.Outcome), Unavailable503Count = row.Unavailable503Count, Final503 = row.Final503,
                IngressFaultCount = row.IngressFaultCount, FinalIngressFault = row.FinalIngressFault
            };
        }
        return formattedPages[category] = items;
    }

    private static string SimulatedCode(string outcome) => outcome switch
    {
        "密码正确" => "SIM-01", "密码错误" => "SIM-02", "未激活" => "SIM-03", "锁定" => "SIM-04",
        "双重验证" => "SIM-05", "不存在" => "SIM-06", "超时" => "SIM-07", "其他" => "SIM-08", _ => "—"
    };
}
