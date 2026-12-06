using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Node.Host;

internal sealed record SoftwareRelease(string Version, bool IsNewer, string Notes, string PageUrl,
    string ExeUrl, string ChecksumUrl, long ExeBytes);
internal sealed record StagedSoftwareUpdate(string Version, string ExePath, string ScriptPath, string Sha256);

internal static class SoftwareUpdater
{
    internal const string Repository = "qqwq122825/fastappidc-";
    private const long MaximumExeBytes = 512L * 1024 * 1024;
    private static readonly Uri LatestRelease = new($"https://api.github.com/repos/{Repository}/releases/latest");

    internal static async Task<SoftwareRelease> CheckAsync(string currentVersion, CancellationToken token)
    {
        using var http = Client(TimeSpan.FromSeconds(20));
        using var response = await http.GetAsync(LatestRelease, token);
        response.EnsureSuccessStatusCode();
        return ParseRelease(await response.Content.ReadAsStringAsync(token), currentVersion);
    }

    internal static SoftwareRelease ParseRelease(string json, string currentVersion)
    {
        using var document = JsonDocument.Parse(json); var root = document.RootElement;
        var tag = root.GetProperty("tag_name").GetString()?.Trim() ?? throw new InvalidDataException("更新信息缺少版本号。");
        var latestText = tag.TrimStart('v', 'V');
        if (!Version.TryParse(latestText, out var latest) || !Version.TryParse(currentVersion, out var current))
            throw new InvalidDataException("更新版本号格式无效。");
        string exeUrl = "", checksumUrl = ""; long exeBytes = 0;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? ""; var url = asset.GetProperty("browser_download_url").GetString() ?? "";
            if (name.Equals("NodeController.exe", StringComparison.OrdinalIgnoreCase))
            { exeUrl = url; exeBytes = asset.TryGetProperty("size", out var size) ? size.GetInt64() : 0; }
            else if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase)) checksumUrl = url;
        }
        var newer = latest > current;
        if (newer && (exeUrl.Length == 0 || checksumUrl.Length == 0)) throw new InvalidDataException("最新版本缺少 EXE 或 SHA-256 校验文件。");
        if (exeBytes > MaximumExeBytes) throw new InvalidDataException("更新文件大小异常。");
        return new(latestText, newer, root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
            root.TryGetProperty("html_url", out var page) ? page.GetString() ?? "" : "", exeUrl, checksumUrl, exeBytes);
    }

    internal static async Task<StagedSoftwareUpdate> StageAsync(SoftwareRelease release, string targetExe, IProgress<int>? progress, CancellationToken token)
    {
        if (!release.IsNewer) throw new InvalidOperationException("当前已经是最新版本。");
        var root = Path.Combine(Path.GetDirectoryName(targetExe) ?? AppContext.BaseDirectory, ".updates", "v" + release.Version);
        Directory.CreateDirectory(root);
        var staged = Path.Combine(root, "NodeController.exe"); var part = staged + ".download"; var script = Path.Combine(root, "apply-update.cmd");
        using var http = Client(TimeSpan.FromMinutes(15));
        var checksums = await http.GetStringAsync(new Uri(release.ChecksumUrl), token);
        if (!TryReadExpectedHash(checksums, out var expected)) throw new InvalidDataException("无法读取发布版本的 SHA-256。");
        try
        {
            using var response = await http.GetAsync(new Uri(release.ExeUrl), HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode(); var length = response.Content.Headers.ContentLength ?? release.ExeBytes;
            if (length > MaximumExeBytes) throw new InvalidDataException("更新文件大小异常。");
            await using (var input = await response.Content.ReadAsStreamAsync(token))
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, true))
            {
                var buffer = new byte[1024 * 1024]; long copied = 0;
                while (true)
                {
                    var read = await input.ReadAsync(buffer, token); if (read == 0) break;
                    copied += read; if (copied > MaximumExeBytes) throw new InvalidDataException("更新文件大小异常。");
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    if (length > 0) progress?.Report((int)Math.Clamp(copied * 100 / length, 0, 100));
                }
                await output.FlushAsync(token);
            }
            string actual;
            await using (var stream = File.OpenRead(part)) actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual)))
                throw new InvalidDataException("下载文件 SHA-256 校验失败，已拒绝安装。");
            File.Move(part, staged, true);
            File.WriteAllText(script, BuildApplyScript(Environment.ProcessId, targetExe, staged, release.Version), new UTF8Encoding(false));
            progress?.Report(100); return new(release.Version, staged, script, actual);
        }
        catch { try { File.Delete(part); } catch { } throw; }
    }

    internal static void Launch(StagedSoftwareUpdate update) =>
        _ = Process.Start(new ProcessStartInfo(update.ScriptPath) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(update.ScriptPath)! })
            ?? throw new InvalidOperationException("无法启动更新替换程序。");

    internal static bool TryReadExpectedHash(string text, out string hash)
    {
        foreach (var line in text.Replace("\r", "").Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1].TrimStart('*').Equals("NodeController.exe", StringComparison.OrdinalIgnoreCase)
                && parts[0].Length == 64 && parts[0].All(Uri.IsHexDigit))
            { hash = parts[0].ToLowerInvariant(); return true; }
        }
        hash = ""; return false;
    }

    internal static string BuildApplyScript(int pid, string targetExe, string stagedExe, string version)
    {
        static string Batch(string value) => value.Replace("%", "%%");
        var backup = Path.Combine(Path.GetDirectoryName(stagedExe)!, "NodeController.previous.exe");
        return $"""
@echo off
setlocal DisableDelayedExpansion
set "PID={pid}"
set "TARGET={Batch(targetExe)}"
set "NEW={Batch(stagedExe)}"
set "BACKUP={Batch(backup)}"
:wait_process
tasklist /FI "PID eq %PID%" /NH 2>NUL | findstr /R /C:"[ ]%PID%[ ]" >NUL
if not errorlevel 1 (
  ping 127.0.0.1 -n 2 >NUL
  goto wait_process
)
copy /Y "%TARGET%" "%BACKUP%" >NUL
set /A TRY=0
:replace
set /A TRY+=1
copy /Y "%NEW%" "%TARGET%" >NUL && goto replaced
if %TRY% GEQ 30 goto failed
ping 127.0.0.1 -n 2 >NUL
goto replace
:replaced
start "" "%TARGET%" --updated-from "{Batch(version)}"
exit /B 0
:failed
copy /Y "%BACKUP%" "%TARGET%" >NUL
start "" "%TARGET%" --update-failed
exit /B 1
""";
    }

    private static HttpClient Client(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("NodeController", Node.Contracts.HealthInfo.CurrentVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28"); return client;
    }
}
