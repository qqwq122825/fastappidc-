using System.Text.Json;
using Node.Contracts;

namespace Node.Host;

internal sealed partial class LauncherForm
{
    private readonly Button updateButton = new() { Text = "检查更新", AutoSize = true };
    private bool updateBusy, controllerUpdatePolling;
    private StagedSoftwareUpdate? pendingStagedUpdate;
    private bool pendingStagedFromController;

    private bool UpdateBlocked => currentDataFile is { State: "Running" } || fileStarting || fileExporting || registeringFile ||
        testPending || localNetworkBusy || lastActivity is { NetworkBusy: true } or { FileBusy: true };

    private async Task CheckForUpdatesAsync(bool manual, bool controllerRequested = false, string requestedVersion = "")
    {
        if (updateBusy || IsDisposed) return;
        updateBusy = true; updateButton.Text = "检查中…"; UpdateButtons();
        try
        {
            var release = await SoftwareUpdater.CheckAsync(HealthInfo.CurrentVersion, CancellationToken.None);
            updateButton.Text = release.IsNewer ? $"升级 v{release.Version}" : "已是最新版";
            if (requestedVersion.Length > 0 && Version.TryParse(requestedVersion, out var requested) && Version.TryParse(release.Version, out var published) && published < requested)
                throw new InvalidDataException($"总控要求 v{requestedVersion}，发布源当前只有 v{release.Version}。");
            if (!release.IsNewer)
            {
                if (controllerRequested) await ApiAsync<UpdateCommandView>("/updates/satisfied", HttpMethod.Post, new { });
                if (manual) MessageBox.Show(this, $"当前版本 v{HealthInfo.CurrentVersion} 已是最新版。", "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (controllerRequested) await DownloadAndInstallAsync(release, true);
            else if (manual) await ConfirmAndInstallAsync(release);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
        {
            updateButton.Text = "检查更新"; RunLog.Error("update", "check-failed", error);
            if (controllerRequested) await RequeueControllerUpdateAsync();
            if (manual) MessageBox.Show(this, "暂时无法获取更新信息，请检查网络后重试。\n\n" + DisplayText(error.Message), "检查更新失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { updateBusy = false; UpdateButtons(); }
    }

    private async Task ConfirmAndInstallAsync(SoftwareRelease release)
    {
        if (UpdateBlocked)
        {
            MessageBox.Show(this, $"发现新版 v{release.Version}。\n\n当前任务、文件解析或导出仍在进行；为保护数据，请结束后再点击升级。", "暂不能升级", MessageBoxButtons.OK, MessageBoxIcon.Information); return;
        }
        var notes = string.IsNullOrWhiteSpace(release.Notes) ? "本次版本未填写更新说明。" : release.Notes.Trim();
        if (notes.Length > 1800) notes = notes[..1800] + "…";
        if (MessageBox.Show(this, $"当前版本：v{HealthInfo.CurrentVersion}\n最新版本：v{release.Version}\n\n{notes}\n\n点击“是”后将下载并校验新版，随后自动关闭、替换并重启。data 与全局设置不会删除。",
            "发现新版本", MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button1) != DialogResult.Yes) return;
        await DownloadAndInstallAsync(release, false);
    }

    private async Task DownloadAndInstallAsync(SoftwareRelease release, bool controllerRequested)
    {
        if (UpdateBlocked) { updateButton.Text = controllerRequested ? "总控更新·等待任务" : $"升级 v{release.Version}"; return; }
        var target = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(target) || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("当前不是可更新的 Windows EXE。请下载一次完整新版。");
        var progress = new Progress<int>(value => updateButton.Text = $"下载 {value}%");
        RunLog.Info("update", "download-start", $"source={(controllerRequested ? "controller" : "native")} from={HealthInfo.CurrentVersion} to={release.Version}");
        StagedSoftwareUpdate staged;
        try { staged = await SoftwareUpdater.StageAsync(release, target, progress, CancellationToken.None); }
        catch (Exception error)
        {
            RunLog.Error("update", "download-failed", error);
            if (controllerRequested) await RequeueControllerUpdateAsync();
            if (!controllerRequested) MessageBox.Show(this, "新版下载或校验失败，旧版本未作任何改动。\n\n" + DisplayText(error.Message), "升级失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        pendingStagedUpdate = staged; pendingStagedFromController = controllerRequested;
        if (UpdateBlocked) { updateButton.Text = "新版已下载·等待空闲"; return; }
        await ApplyStagedUpdateAsync(staged, controllerRequested);
    }

    private async Task ApplyStagedUpdateAsync(StagedSoftwareUpdate staged, bool controllerRequested)
    {
        busy = true; updateButton.Text = "正在重启…"; UpdateButtons();
        try
        {
            await StopCoreAsync(); RunLog.Info("update", "apply", $"source={(controllerRequested ? "controller" : "native")} to={staged.Version} sha256={staged.Sha256}");
            pendingStagedUpdate = null;
            SoftwareUpdater.Launch(staged); allowClose = true; Close();
        }
        catch (Exception error)
        {
            busy = false; updateButton.Text = $"升级 v{staged.Version}"; UpdateButtons(); RunLog.Error("update", "apply-failed", error);
            if (!controllerRequested) MessageBox.Show(this, "无法启动替换程序，旧版本仍可继续使用。\n\n" + DisplayText(error.Message), "升级未应用", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task PollControllerUpdateAsync(ActivitySnapshot snapshot)
    {
        if (controllerUpdatePolling || updateBusy || string.IsNullOrEmpty(baseUrl) || IsDisposed) return;
        controllerUpdatePolling = true;
        try
        {
            if (pendingStagedUpdate is { } staged)
            {
                if (UpdateBlocked) { updateButton.Text = "新版已下载·等待空闲"; return; }
                await ApplyStagedUpdateAsync(staged, pendingStagedFromController); return;
            }
            var command = await ApiAsync<UpdateCommandView>("/updates/status");
            if (command is null || command.State is "Idle" or "Claimed" or "Satisfied") return;
            var busyNow = snapshot.NetworkBusy || snapshot.FileBusy || UpdateBlocked;
            if (busyNow) { updateButton.Text = "总控更新·等待任务"; return; }
            var claimed = await ApiAsync<UpdateCommandView>("/updates/claim", HttpMethod.Post, new { });
            if (claimed?.State == "Claimed") await CheckForUpdatesAsync(false, true, claimed.RequestedVersion);
        }
        catch (HttpRequestException error) { RunLog.Error("update", "controller-command-poll-failed", error); }
        finally { controllerUpdatePolling = false; }
    }

    private async Task RequeueControllerUpdateAsync()
    {
        try { await ApiAsync<UpdateCommandView>("/updates/retry", HttpMethod.Post, new { }); }
        catch (Exception error) { RunLog.Error("update", "controller-command-requeue-failed", error); }
    }
}
