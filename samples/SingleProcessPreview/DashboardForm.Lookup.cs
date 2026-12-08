using System.Drawing;
using System.Windows.Forms;
using OfflineDesktop;

namespace SingleProcessPreview;

internal sealed partial class DashboardForm
{
    private readonly TextBox lookupText = new()
    {
        Name = "scaleLookupText", AccessibleName = "完整模拟账号或模拟邮箱", MaxLength = 64,
        PlaceholderText = "完整账号或模拟邮箱，如 demo001@example.test", Dock = DockStyle.Fill,
        Margin = new Padding(0, 4, 6, 2)
    };
    private readonly Button lookupSubmit = Action("scaleLookupSubmit", "查询");
    private readonly Button lookupRecent = Action("scaleLookupRecent", "返回最近");
    private readonly SemaphoreSlim lookupReader = new(1, 1);
    private CancellationTokenSource? lookupRequest;
    private string? lookupAccount;
    private int lookupDeviceLimit;
    private bool lookupActive;

    private Control BuildLookupBar()
    {
        var bar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        foreach (var b in new[] { lookupSubmit, lookupRecent })
        {
            b.Dock = DockStyle.Fill;
            b.MinimumSize = new Size(61, 25);
            b.Margin = new Padding(3, 1, 0, 4);
        }
        bar.Controls.Add(lookupText, 0, 0);
        bar.Controls.Add(lookupSubmit, 1, 0);
        bar.Controls.Add(lookupRecent, 2, 0);
        tips.SetToolTip(lookupText, "精确查询当前任务及所选分类的已提交结果，最多 100 条。可用 demo001 或 demo001@example.test。");
        tips.SetToolTip(lookupRecent, "清除查询，恢复自动更新的最近 100 条结果。");
        return bar;
    }

    private void BindDesktopLookup()
    {
        lookupSubmit.Click += async (_, _) => await FindDesktopRowsAsync();
        lookupRecent.Click += (_, _) => { LeaveDesktopLookup(clearInput: true); ShowPage(); };
        lookupText.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await FindDesktopRowsAsync();
        };
        lookupText.TextChanged += (_, _) =>
        {
            if (disposed || IsDisposed || Disposing || exitPending) return;
            if (lookupActive) { LeaveDesktopLookup(clearInput: false); ShowPage(); }
            UpdateLookupButtons();
        };
        filter.SelectedIndexChanged += async (_, _) =>
        {
            if (disposed || IsDisposed || Disposing || exitPending) return;
            if (lookupActive && lookupAccount != null) await FindDesktopRowsAsync();
            else { LeaveDesktopLookup(clearInput: false); ShowPage(); }
        };
    }

    private void UpdateLookupButtons()
    {
        lookupSubmit.Enabled = !exitPending && LastDatabase != null && lookupText.TextLength != 0;
        lookupRecent.Enabled = !exitPending && (lookupActive || lookupText.TextLength != 0);
    }

    private void CancelDesktopLookup()
    {
        var old = lookupRequest;
        lookupRequest = null;
        old?.Cancel();
    }

    private void LeaveDesktopLookup(bool clearInput)
    {
        CancelDesktopLookup();
        lookupActive = false;
        lookupAccount = null;
        if (clearInput) lookupText.Clear();
        UpdateLookupButtons();
    }

    private void PresentResultRows(RowView[] visible, string captionText)
    {
        rows = visible;
        results.Text = captionText;
        if (grid.RowCount != rows.Length) grid.RowCount = rows.Length;
        grid.Invalidate();
    }

    // Only an explicit search or category change reads the store. Periodic progress and
    // the independent web preview keep their bounded caches without refreshing this search.
    private async Task FindDesktopRowsAsync()
    {
        if (disposed || IsDisposed || Disposing || exitPending) return;
        CancelDesktopLookup();
        lookupAccount = null;
        if (string.IsNullOrWhiteSpace(lookupText.Text))
        {
            LeaveDesktopLookup(clearInput: true); ShowPage(); return;
        }
        lookupActive = true;
        UpdateLookupButtons();
        if (!OfflineFixtureInput.TryAccount(lookupText.Text, out var account))
        {
            PresentResultRows([], "请输入完整模拟账号或模拟邮箱，如 demo001@example.test。"); return;
        }
        if (LastDatabase is not string database)
        {
            PresentResultRows([], "当前任务尚无已提交结果。"); return;
        }
        lookupAccount = account;
        int category = Math.Max(0, filter.SelectedIndex), total = parsedRows, limit = lookupDeviceLimit;
        var labels = activeLabels;
        using var request = new CancellationTokenSource();
        lookupRequest = request;
        using var span = DebugTrace.Measure("ui.results.lookup");
        PresentResultRows([], $"正在查询  ·  {account}");
        bool Current() => ReferenceEquals(lookupRequest, request) && LastDatabase == database &&
            !IsDisposed && !Disposing && !exitPending;
        try
        {
            // Only one reader per window. Newer intents can cancel a queued or active read.
            await lookupReader.WaitAsync(request.Token);
            RowView[] found;
            try
            {
                found = await DesktopStoredLookup.FindAsync(database, labels, total, limit, category, account, request.Token);
            }
            finally { lookupReader.Release(); }
            if (!Current()) return;
            PresentResultRows(found, found.Length == 0 ? $"未找到  ·  {account}  ·  当前分类已提交结果" :
                $"查询结果  ·  {account}  ·  {found.Length} 行（最多 100 条）");
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (NotSupportedException)
        {
            if (Current()) PresentResultRows([], "此目录不支持运行中查询，任务结束后可查询。");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
        {
            span.Fail();
            if (Current()) PresentResultRows([], "查询失败，请稍后重试。");
        }
        finally { if (ReferenceEquals(lookupRequest, request)) lookupRequest = null; }
    }
}
