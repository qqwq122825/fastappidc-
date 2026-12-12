using Node.Engine;
using Node.Engine.Verification;
using RealTaskUi;

// 离线自证：真实引擎 + 模拟账号验证器（不发网络请求），走引擎的有序提交与设备池。
var root = Path.Combine(Path.GetTempPath(), "realtask-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var txt = Path.Combine(root, "rows.txt");
File.WriteAllText(txt, string.Join("\n", Enumerable.Range(1, 60).Select(i => $"u{i}@example.com----p{i}")));

using var session = new RealSession(Path.Combine(root, "data"), new RealTaskCheck.MockDeviceRegistrar(), new OfflineVerifier());
var started = session.Start(txt, concurrency: 4);
Console.WriteLine($"start: phase={started.Phase} total={started.Total} concurrency={started.Concurrency}");

var watch = System.Diagnostics.Stopwatch.StartNew();
RealRunState state = started;
while (watch.ElapsedMilliseconds < 30_000)
{
    state = session.Poll();
    if (watch.ElapsedMilliseconds % 1000 < 210) Console.WriteLine($"t={watch.ElapsedMilliseconds}ms phase={state.Phase} done={state.Done} total={state.Total} inFlight={state.InFlight} peak={state.PeakInFlight}");
    if (!state.Active) break;
    await Task.Delay(200);
}
Console.WriteLine($"end: phase={state.Phase} done={state.Done}/{state.Total} peak={state.PeakInFlight} preparing={state.Preparing} error='{state.Error}'");
Console.WriteLine("counts: " + string.Join(", ", state.Counts.Select(p => $"{p.Key}={p.Value}")));
var page = session.Rows("all", 1, 10);
Console.WriteLine($"rows(all): total={page.Total} returned={page.Rows.Count} first={(page.Rows.Count > 0 ? page.Rows[0].Account : "-")}");
Console.WriteLine(state.Done == state.Total && state.Total == 60 ? "REAL_CHECK=PASS" : "REAL_CHECK=FAIL");

sealed class OfflineVerifier : IAccountVerifier
{
    public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request, CancellationToken token)
    {
        await Task.Delay(5, token);
        return new(AccountOutcome.PasswordIncorrect, Evidence: new(null, "OFFLINE_MOCK"));
    }
}
