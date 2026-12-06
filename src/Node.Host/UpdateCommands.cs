namespace Node.Host;

internal sealed record UpdateCommandRequest(string Version = "", bool WaitForIdle = true);
internal sealed record UpdateCommandView(string State, string CurrentVersion, string RequestedVersion, string RequestId,
    string RequestedUtc, bool Busy, string Message);

// Transport-neutral coordinator: today it is driven by the local EXE and authenticated HTTP;
// a future central controller can use the same request/status contract without owning UI code.
internal sealed class UpdateCommandBroker
{
    private readonly object sync = new();
    private string state = "Idle", version = "", requestId = "", requestedUtc = "";

    internal UpdateCommandView Request(UpdateCommandRequest request, bool busy)
    {
        if (!request.WaitForIdle) throw new ArgumentException("节点更新必须等待任务空闲，禁止强制中断任务。");
        if (request.Version.Length > 0 && !Version.TryParse(request.Version.TrimStart('v', 'V'), out _)) throw new ArgumentException("目标版本格式无效。");
        lock (sync)
        {
            version = request.Version.TrimStart('v', 'V'); requestId = Guid.NewGuid().ToString("N"); requestedUtc = DateTimeOffset.UtcNow.ToString("O");
            state = busy ? "WaitingForIdle" : "Ready"; return View(busy);
        }
    }

    internal UpdateCommandView Status(bool busy)
    {
        lock (sync) { if (state == "WaitingForIdle" && !busy) state = "Ready"; return View(busy); }
    }

    internal UpdateCommandView? Claim(bool busy)
    {
        lock (sync)
        {
            if (state is "Idle" or "Claimed" or "Satisfied") return null;
            if (busy) { state = "WaitingForIdle"; return View(true); }
            state = "Claimed"; return View(false);
        }
    }

    internal UpdateCommandView Retry(bool busy)
    {
        lock (sync) { if (state == "Claimed") state = busy ? "WaitingForIdle" : "Ready"; return View(busy); }
    }

    internal UpdateCommandView Satisfy()
    {
        lock (sync) { state = "Satisfied"; return View(false); }
    }

    private UpdateCommandView View(bool busy) => new(state, Node.Contracts.HealthInfo.CurrentVersion, version, requestId, requestedUtc, busy,
        state switch { "WaitingForIdle" => "节点有任务，已排队等待空闲。", "Ready" => "节点空闲，可开始安全更新。", "Claimed" => "本机更新器已接收指令。", "Satisfied" => "节点版本已经满足指令。", _ => "没有待执行的更新指令。" });
}

internal static class SoftwareUpdateContract
{
    internal static object Run()
    {
        const string hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var release = SoftwareUpdater.ParseRelease("""{"tag_name":"v2026.12.6.4","html_url":"https://example.invalid/release","body":"notes","assets":[{"name":"NodeController.exe","browser_download_url":"https://example.invalid/app.exe","size":123},{"name":"SHA256SUMS.txt","browser_download_url":"https://example.invalid/sha","size":90}]}""", "2026.12.6.3");
        var accepted = SoftwareUpdater.TryReadExpectedHash(hash + "  NodeController.exe\n", out var parsed) && parsed == hash;
        var rejected = !SoftwareUpdater.TryReadExpectedHash("bad  NodeController.exe\n", out _);
        var script = SoftwareUpdater.BuildApplyScript(1234, @"C:\Apps\NodeController.exe", @"C:\Apps\.updates\v2026.12.6.4\NodeController.exe", release.Version);
        var broker = new UpdateCommandBroker(); var waiting = broker.Request(new("2026.12.6.4"), true); var ready = broker.Status(false); var claimed = broker.Claim(false); var retried = broker.Retry(false);
        return new { updateContractVersion = 2, repository = SoftwareUpdater.Repository, release.IsNewer, checksumAccepted = accepted, checksumRejected = rejected,
            waitsForOldPid = script.Contains("tasklist") && script.Contains("1234"), restartsNewExe = script.Contains("start \"\" \"%TARGET%\""),
            preservesDataDirectory = !script.Contains("data\\", StringComparison.OrdinalIgnoreCase), waitsForIdle = waiting.State == "WaitingForIdle" && ready.State == "Ready",
            controllerClaim = claimed?.State == "Claimed", failedDownloadRequeued = retried.State == "Ready", forceInterruptionRejected = RejectForce(broker), assets = new[] { "NodeController.exe", "SHA256SUMS.txt" } };
    }

    private static bool RejectForce(UpdateCommandBroker broker)
    { try { broker.Request(new("2026.12.6.4", false), false); return false; } catch (ArgumentException) { return true; } }
}
