using System.Diagnostics;
using System.Globalization;
using System.Windows.Forms;

namespace SingleProcessPreview;

internal sealed partial class DashboardWebTest
{
    // Reuse the live 300-row, all-timeout web-uploaded run. These are the actual
    // controls, result cache, committed SQLite file, web session and export path.
    internal async Task<int> VerifyDesktopLookupAndExports(DashboardForm form, DataGridView grid, ComboBox filter)
    {
        T Find<T>(string name) where T : Control => form.Controls.Find(name, true).OfType<T>().Single();
        var input = Find<TextBox>("scaleLookupText");
        var search = Find<Button>("scaleLookupSubmit");
        var recent = Find<Button>("scaleLookupRecent");
        var status = Find<Control>("scaleLookupStatus");
        int[] Visible() => grid.Rows.Cast<DataGridViewRow>()
            .Select(r => Convert.ToInt32(r.Cells[0].Value, CultureInfo.InvariantCulture)).ToArray();
        void Submit(string query) { input.Text = query; search.PerformClick(); }
        async Task Wait(Func<bool> predicate, int code)
        {
            var elapsed = Stopwatch.StartNew();
            while (!predicate()) { Check(elapsed.ElapsedMilliseconds < 8_500, code); await Task.Delay(20); }
        }
        bool IsFound() => status.Text.Contains("查询结果") && grid.RowCount == 1 &&
            Equals(grid.Rows[0].Cells[1].Value, Account(1)) && Equals(grid.Rows[0].Cells[2].Value, Password(1)) &&
            Convert.ToInt32(grid.Rows[0].Cells[0].Value) == 1;
        bool NoMatch() => status.Text.Contains("未找到") && grid.RowCount == 0;

        var expected = Visible();
        Check(filter.SelectedIndex == 7 && expected.Length == 100 && !expected.Contains(1), 951);
        Submit(Account(1));
        await Wait(IsFound, 952);

        // A desktop lookup must not replace the embedded web page's recent 100
        // or constrain a ZIP/TXT export to the grid's single matching row.
        var page = await State(7);
        Check(page.GetProperty("items").EnumerateArray()
            .Select(x => x.GetProperty("number").GetInt32()).SequenceEqual(expected), 953);
        int exported = await VerifyExports();

        recent.PerformClick();
        await Wait(() => Visible().SequenceEqual(expected), 954);
        Submit(Account(1) + "@example.test");
        await Wait(IsFound, 955);
        filter.SelectedIndex = 1;
        await Wait(NoMatch, 956);
        filter.SelectedIndex = 7;
        await Wait(IsFound, 957);
        Submit("demo101"); // Same decimal magnitude, different synthetic identifier.
        await Wait(NoMatch, 958);
        Submit("unrelated@outside.invalid");
        await Wait(() => status.Text.Contains("请输入") && grid.RowCount == 0, 959);
        recent.PerformClick();
        await Wait(() => Visible().SequenceEqual(expected), 960);
        return exported;
    }

    // Keep a writer open. Only rows actually present in its committed table
    // may appear, regardless of how many matching source labels were parsed.
    internal static async Task VerifyDesktopLookupStore(string root)
    {
        const int total = 132, quota = 5;
        var builder = new SyntheticLabels.Builder();
        for (int i = 1; i <= total; ++i)
            builder.Add(i == 130 ? 107u : i >= 131 ? 1003u : 1007u, (uint)(10_000 + i));
        var labels = builder.Finish();
        using var store = new SimulationStore(root, total);
        StoredOutcome Row(int i, int cat) => new(i, cat, 0, 3_100)
            { DeviceLabel = 1, DeviceUseCount = 1 };
        var batch = Enumerable.Range(1,130).Select(i => Row(i, i <= 121 ? 1 : 2)).ToArray();
        store.Append(batch, batch.Length);
        Task<RowView[]> Lookup(string account, int cat = 0, CancellationToken ct = default) =>
            DesktopStoredLookup.FindAsync(store.FilePath, labels, total, quota, cat, account, ct);

        var limited = await Lookup("demo007");
        Check(limited.Length == 100 && limited.Select(r => r.Number).SequenceEqual(Enumerable.Range(30,100).Reverse()) &&
            limited.All(r => r.Account == "demo007" && r.DeviceUsage.Max == quota), 961);
        var selected = await Lookup("demo007", 2);
        Check(selected.Select(r => r.Number).SequenceEqual(Enumerable.Range(122,8).Reverse()) &&
            selected.All(r => r.Outcome == "密码错误"), 962);
        var zeroes = await Lookup("demo07");
        Check(zeroes.Length == 1 && zeroes[0].Number == 130 && zeroes[0].Password == "mock0130", 963);

        // A legitimate first insert followed by a duplicate PK rolls back the
        // whole batch. The label map already contains #131, but SQLite does not.
        try { store.Append([Row(131, 1), batch[0]], 2); throw new Failure(964); }
        catch (IOException) { }
        Check((await Lookup("demo003")).Length == 0, 965);
        store.Append([Row(131, 1)], 1);
        var committed = await Lookup("demo003");
        Check(committed.Length == 1 && committed[0].Number == 131 && committed[0].Password == "mock0131", 966);
        using var token = new CancellationTokenSource();
        token.Cancel();
        try { await Lookup("demo003", ct: token.Token); throw new Failure(967); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }

        // Ordinal-format sources do not have a packed label map.
        var ordinal = await DesktopStoredLookup.FindAsync(store.FilePath, null, total, quota, 1,
            "demo00000131", CancellationToken.None);
        Check(ordinal.Length == 1 && ordinal[0].Number == 131 && ordinal[0].Password == "mock00000131", 968);
    }
}
