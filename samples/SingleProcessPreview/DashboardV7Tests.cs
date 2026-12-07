using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace SingleProcessPreview;

internal sealed partial class DashboardWebTest
{
    // Both clients must display exactly the public RowView columns in the same order.
    private static readonly string[] ResultColumns =
    [
        "行号", "账号", "密码", "结果分类", "耗时(ms)", "超时次数", "入口切换次数", "尝试次数", "设备用量(used/max)", "原因文案"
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

    // The projected HTTP row, the grid and the independently committed result must agree.
    // Read the backing values in the test only, without adding protocol details to the UI.
    internal async Task<(int Unavailable, int Ingress)> VerifyFaultRows(DataGridView grid, string database, int quota)
    {
        var state = await State(8);
        var items = state.GetProperty("items").EnumerateArray().ToArray();
        Check(items.Length == 100 && grid.RowCount == items.Length && I(state, "deviceUses") != quota, 719);
        var stored = await Task.Run(() => items.Select(r => SimulationStore.InspectRow(database, I(r, "number"))).ToArray());
        int seen503 = 0, seenIngress = 0;
        for (int i = 0; i < items.Length; i++)
        {
            var r = items[i];
            var cells = grid.Rows[i].Cells;
            var sql = stored[i];
            var usage = r.GetProperty("deviceUsage");
            string reason = S(r, "reason")!;
            Check(sql.Category == 8 && sql.Milliseconds == r.GetProperty("elapsedMs").GetInt64() &&
                I(r,"timeoutCount") == sql.TimeoutCount && I(r,"attemptCount") == sql.Retries + 1 &&
                I(r,"entrySwitchCount") == 0 && I(usage,"used") == sql.DeviceUseCount && I(usage,"max") == quota &&
                S(r,"outcome") == "其他", 720);
            CheckCells(r, cells);
            Check(!(sql.Final503 && sql.FinalIngressFault) && sql.Unavailable503Count == (sql.Final503 ? 1 : 0) &&
                sql.IngressFaultCount == (sql.FinalIngressFault ? 1 : 0), 721);
            if (sql.Final503) { Check(reason.Contains("503") && reason.Contains("模拟"), 722); seen503++; }
            if (sql.FinalIngressFault) { Check(reason.Contains("入口故障") && !reason.Contains("503"), 723); seenIngress++; }
        }
        Check(seen503 > 0 && seenIngress > 0, 724);
        return (seen503, seenIngress);
    }

    private static void CheckCells(JsonElement row, DataGridViewCellCollection cells)
    {
        var usage = row.GetProperty("deviceUsage");
        Check(cells.Count == ResultColumns.Length && Convert.ToInt32(cells[0].Value) == I(row,"number") &&
            Equals(cells[1].Value, S(row,"account")) && Equals(cells[2].Value, S(row,"password")) &&
            Equals(cells[3].Value, S(row,"outcome")) && Convert.ToInt64(cells[4].Value) == row.GetProperty("elapsedMs").GetInt64() &&
            Convert.ToInt32(cells[5].Value) == I(row,"timeoutCount") && Convert.ToInt32(cells[6].Value) == I(row,"entrySwitchCount") &&
            Convert.ToInt32(cells[7].Value) == I(row,"attemptCount") && Equals(cells[8].Value, $"{I(usage,"used")}/{I(usage,"max")}") &&
            Equals(cells[9].Value, S(row,"reason")), 742);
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
        CheckCells(row, cells);
        Check(I(row,"timeoutCount") == 2 && I(row,"attemptCount") == 2 && I(row,"entrySwitchCount") == 0 &&
            I(row.GetProperty("deviceUsage"), "max") == 4 && S(row,"outcome") == "超时" &&
            S(row,"reason")!.Contains("超时"), 725);
    }
}
