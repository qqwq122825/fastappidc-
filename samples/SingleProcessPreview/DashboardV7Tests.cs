using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace SingleProcessPreview;

internal sealed partial class DashboardWebTest
{
    // Matches the active and historical table headers in main/src/Node.Host/wwwroot/index.html.
    private static readonly string[] ResultColumns =
    [
        "#", "账号", "密码", "状态", "验证耗时", "SRP计算耗时", "超时次数", "设备ID（缩略）", "设备型号",
        "OS版本", "使用", "HTTP", "业务码", "阶段", "原因", "苹果原始原因", "超时详情"
    ];

    internal async Task<int> ValidateColumnsAndCapacity(DashboardForm form, DataGridView grid)
    {
        Check(grid.Columns.Cast<DataGridViewColumn>().OrderBy(c => c.DisplayIndex)
            .Select(c => c.HeaderText).SequenceEqual(ResultColumns), 710);
        var page = await Send("/");
        Check(page.Code == 200 && Regex.Matches(page.Body, @"<thead\b[^>]*>(.*?)</thead>", RegexOptions.Singleline | RegexOptions.IgnoreCase)
            .Any(head => Regex.Matches(head.Groups[1].Value, @"<th\b[^>]*>(.*?)</th>", RegexOptions.Singleline | RegexOptions.IgnoreCase)
                .Select(cell => WebUtility.HtmlDecode(cell.Groups[1].Value).Trim()).SequenceEqual(ResultColumns)), 711);

        var original = SimulationView.Current;
        Check(Denied((await Send("/capacity", authenticated: false)).Code) && (await Send("/capacity", "{}")).Code == 404, 712);
        var reply = await Send("/capacity");
        Check(reply.Code == 200, 713);
        using var doc = JsonDocument.Parse(reply.Body);
        var root = doc.RootElement;
        Check((I(root,"target"), I(root,"limit"), I(root,"ttlSeconds"), I(root,"leadSeconds")) == (200,300,60,30), 714);
        var points = root.GetProperty("points").EnumerateArray().ToArray();
        var expected = new[] { (0,200,200,0,0), (30,200,200,0,0), (32,300,200,100,0), (60,100,100,0,100), (62,200,200,0,0) };
        var settings = form.Controls.Find("scaleSettings", true).OfType<Button>().Single();
        var menu = settings.ContextMenuStrip ?? throw new Failure(906);
        settings.PerformClick();
        Check(menu.Visible && menu.Items.Count == 2 &&
            menu.Items[0] is ToolStripMenuItem { Name: "scaleWeb", Text: "网页访问" } &&
            menu.Items[1] is ToolStripMenuItem { Name: "scaleCapacity", Text: "容量演示" }, 906);
        try { menu.Items[1].PerformClick(); }
        finally { menu.Close(); }
        var window = form.OwnedForms.Single(f => f.Name == "CapacityDialog");
        try
        {
            var table = (DataGridView)window.Controls.Find("capacityTimeline", true).Single();
            Check(table.RowCount == expected.Length && table.ReadOnly && points.Length == expected.Length, 715);
            for (int i = 0; i < points.Length; i++)
            {
                var p = points[i];
                Check((I(p,"seconds"), I(p,"total"), I(p,"available"), I(p,"draining"), I(p,"shortfall")) == expected[i], 716);
                int N(int c) => Convert.ToInt32(table.Rows[i].Cells[c].Value, CultureInfo.InvariantCulture);
                Check((N(0), N(1), N(2), N(3), N(4)) == expected[i] && !string.IsNullOrWhiteSpace(S(p,"note")), 717);
            }
        }
        finally { window.Close(); }
        Check(ReferenceEquals(original, SimulationView.Current), 718);
        return ResultColumns.Length;
    }

    private static int I(JsonElement row, string field) => row.GetProperty(field).GetInt32();
    private static string? S(JsonElement row, string field) => row.GetProperty(field).GetString();

    // Inspect the HTTP model and actual DataGridView cells after the same real run. With six
    // seconds and no retries, a final ingress failure had no preceding simulated HTTP status.
    internal async Task<(int Unavailable, int Ingress)> VerifyFaultRows(DataGridView grid)
    {
        var state = await State(8);
        var items = state.GetProperty("items").EnumerateArray().ToArray();
        Check(items.Length == 100 && grid.RowCount == items.Length, 719);
        int seen503 = 0, seenIngress = 0;
        for (int i = 0; i < items.Length; i++)
        {
            var r = items[i];
            var cells = grid.Rows[i].Cells;
            var final503 = r.GetProperty("final503").GetBoolean();
            var finalIngress = r.GetProperty("finalIngressFault").GetBoolean();
            int httpCount = I(r,"unavailable503Count"), ingressCount = I(r,"ingressFaultCount"), useCount = I(r,"useCount");
            string? text(int n) => Convert.ToString(cells[n].Value, CultureInfo.CurrentCulture);
            Check(Convert.ToInt32(cells[0].Value) == I(r, "number") && text(1) == S(r,"account") &&
                text(2) == S(r,"password") && text(3) == "其他" && S(r,"outcome") == "其他" &&
                text(4) == $"{r.GetProperty("milliseconds").GetInt64() / 1000d:F2} 秒" && text(5) == "未执行" &&
                Convert.ToInt32(cells[6].Value) == 0 && I(r,"timeoutCount") == 0 && I(r,"retries") == 0 &&
                text(7) == S(r,"deviceId") && text(8) == S(r,"deviceModel") && text(9) == S(r,"osVersion") &&
                Convert.ToInt32(cells[10].Value) == useCount && useCount >= 1 && useCount <= I(state, "deviceUses"), 720);
            Check(!(final503 && finalIngress) && httpCount == (final503 ? 1 : 0) && ingressCount == (finalIngress ? 1 : 0) &&
                text(11) == (final503 ? "503（模拟，最终）" : "—") && text(12) == "SIM-08" && S(r,"businessCode") == text(12) &&
                text(13) == "模拟完成" && S(r,"stage") == text(13) && text(14) == S(r,"reason") && text(15) == "—" &&
                text(16) == "—" && S(r, "timeoutDetail") == text(16), 721);
            if (final503) { Check(text(14)!.Contains("503") && text(14)!.Contains("模拟"), 722); seen503++; }
            if (finalIngress) { Check(text(14)!.Contains("入口故障") && !text(14)!.Contains("503"), 723); seenIngress++; }
        }
        Check(seen503 > 0 && seenIngress > 0, 724);
        return (seen503, seenIngress);
    }

    internal async Task VerifyFaultSummary(SimulationView desktop)
    {
        var reply = await Send("/simulation");
        Check(reply.Code == 200, 729);
        using var doc = JsonDocument.Parse(reply.Body);
        var view = doc.RootElement;
        Check(I(view,"completed") == desktop.Completed && I(view,"committed") == desktop.Committed &&
            I(view,"timeoutEvents") == desktop.TimeoutEvents && I(view,"timedOut") == desktop.TimedOut &&
            I(view,"retries") == desktop.Retries && I(view,"unavailable503Events") == desktop.Unavailable503Events &&
            I(view,"ingressFaultEvents") == desktop.IngressFaultEvents && I(view,"final503Rows") == desktop.Final503Rows &&
            I(view,"finalIngressFaultRows") == desktop.FinalIngressFaultRows, 730);
    }

    internal static void CheckTimeoutDetails(JsonElement row, DataGridViewCellCollection cells)
    {
        Check(I(row,"unavailable503Count") == 0 && I(row,"ingressFaultCount") == 0 &&
            !row.GetProperty("final503").GetBoolean() && !row.GetProperty("finalIngressFault").GetBoolean() &&
            I(row,"timeoutCount") == 2 && I(row,"retries") == 1 && S(row,"businessCode") == "SIM-07" &&
            S(row,"stage") == "模拟完成" && S(row,"timeoutDetail") is {} detail &&
            detail.Contains("2 次") && detail.Contains("超时") && Equals(cells[16].Value, detail) &&
            Equals(cells[11].Value,"—") && Equals(cells[15].Value,"—"), 725);
    }
}
