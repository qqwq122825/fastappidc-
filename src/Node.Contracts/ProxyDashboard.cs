using System.Globalization;
using System.Text;

namespace Node.Contracts;

/// <summary>Presentation-only projection of one real proxy run; no requests, scoring or account logic.</summary>
public sealed record ProxyDashboard
{
    public int Total { get; init; }
    public int Completed { get; init; }
    public int Remaining { get; init; }
    public int GoogleOk { get; init; }
    public int GoogleFailed { get; init; }
    public int ExitOk { get; init; }
    public int ExitFailed { get; init; }
    public int Timeouts { get; init; }
    public int Cancelled { get; init; }
    public double Rate { get; init; }
    public double Percent { get; init; }
    public double MeanElapsedMs { get; init; }

    public static bool GoogleSucceeded(ProbeResult r) => r.StatusCode == 200 && r.Outcome is "Success" or "Succeeded" or "ExitIpFailed";
    public static bool TimedOut(ProbeResult r) => new[] { r.Error, r.ExitIpError }.Any(text =>
        text.Contains("超时", StringComparison.Ordinal) || text.Contains("timed out", StringComparison.OrdinalIgnoreCase) || text.Contains("timeout", StringComparison.OrdinalIgnoreCase));
    public static bool Matches(ProbeResult r, string filter, string search = "")
    {
        if (!string.IsNullOrWhiteSpace(search) && !r.ProxyAddress.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) && !r.ExitIp.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        return filter switch
        {
            "usable" => GoogleSucceeded(r) && r.ExitIp.Length > 0,
            "google-failed" => !GoogleSucceeded(r) && r.Outcome != "Cancelled",
            "exit-failed" => r.Outcome == "ExitIpFailed",
            "timeout" => TimedOut(r), "cancelled" => r.Outcome == "Cancelled", _ => true
        };
    }
    public static ProxyDashboard From(RunSnapshot? snapshot)
    {
        if (snapshot is null) return new();
        var results = snapshot.Results;
        var cancelled = results.Count(r => r.Outcome == "Cancelled");
        var google = results.Count(GoogleSucceeded);
        return new()
        {
            Total = snapshot.Total, Completed = results.Count, Remaining = Math.Max(0, snapshot.Total - results.Count),
            GoogleOk = google, GoogleFailed = results.Count - google - cancelled,
            ExitOk = results.Count(r => r.ExitIp.Length > 0), ExitFailed = results.Count(r => r.Outcome == "ExitIpFailed"),
            Timeouts = results.Count(TimedOut), Cancelled = cancelled,
            Rate = snapshot.ElapsedMs > 0 ? results.Count * 1000d / snapshot.ElapsedMs : 0,
            Percent = snapshot.Total > 0 ? Math.Min(100, results.Count * 100d / snapshot.Total) : 0,
            MeanElapsedMs = results.Count > 0 ? results.Average(r => r.ElapsedMs) : 0
        };
    }
    public static string Csv(IEnumerable<ProbeResult> results)
    {
        static string Cell(string text)
        {
            if (text.Length > 0 && "=+-@\t\r".Contains(text[0])) text = "'" + text;
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }
        var text = new StringBuilder("序号,协议,代理入口,Google,HTTP,出口IP,耗时ms,说明\r\n");
        foreach (var r in results.OrderBy(r => r.Index))
        {
            var fields = new[] { r.Index.ToString(CultureInfo.InvariantCulture), r.ProxyKind.ToString(), r.ProxyAddress,
                GoogleSucceeded(r) ? "成功" : r.Outcome, r.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.ExitIp, r.ElapsedMs.ToString(CultureInfo.InvariantCulture), string.Join("；", new[] { r.Error, r.ExitIpError }.Where(x => x.Length > 0)) };
            text.AppendLine(string.Join(",", fields.Select(Cell)));
        }
        return text.ToString();
    }
}
