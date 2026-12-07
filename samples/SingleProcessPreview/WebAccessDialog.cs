using System.Net;
using System.Net.NetworkInformation;

namespace SingleProcessPreview;

internal sealed class WebAccessDialog : Form
{
    private static WebAccessDialog? window;
    private static readonly SemaphoreSlim Lifetime = new(1, 1);
    private static PreviewServer? server;
    private static volatile bool shuttingDown;
    private readonly ComboBox interfaces = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly TextBox link = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true,
        ScrollBars = ScrollBars.Vertical, WordWrap = true, BackColor = Color.White };
    private readonly Button toggle = ActionButton("开启访问"), copy = ActionButton("复制链接");
    private readonly Label status = Line("访问已关闭。开启后，将完整链接粘贴到浏览器。");
    private bool busy, closeAfterStop;

    private sealed record Choice(string Name, IPAddress IP)
    {
        public override string ToString() => Name;
    }

    internal static void ShowFor(Form owner)
    {
        if (window is { IsDisposed: false }) { window.Activate(); return; }
        window = new WebAccessDialog();
        window.Show(owner);
    }

    private WebAccessDialog()
    {
        Text = "网页访问 · 仅限演示";
        Font = new Font("Microsoft YaHei UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(575, 410);
        MinimumSize = new Size(540, 445);
        BackColor = Color.White;
        MaximizeBox = false;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 7, ColumnCount = 1,
            Padding = new Padding(22, 12, 22, 14) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int h in new[] { 44, 42, 64, 52, 70, 54 })
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(layout);
        layout.Controls.Add(Line("选择访问范围"), 0, 0);
        interfaces.Items.Add(new Choice("仅本机    127.0.0.1", IPAddress.Loopback));
        interfaces.SelectedIndex = 0;
        layout.Controls.Add(interfaces, 0, 1);
        layout.Controls.Add(Line("局域网使用未加密的 HTTP。持有链接的人可以查看匿名模拟统计和切换示例视图。仅在可信网络使用，请勿公开链接。"), 0, 2);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        actions.Controls.AddRange([toggle, copy]);
        copy.Enabled = false;
        layout.Controls.Add(actions, 0, 3);
        layout.Controls.Add(link, 0, 4);
        layout.Controls.Add(status, 0, 5);
        layout.Controls.Add(Line("关闭此窗口即停止分享。重新开启时会生成新链接。"), 0, 6);
        Shown += async (_, _) =>
        {
            try
            {
                var ips = await Task.Run(() =>
                {
                    using var span = DebugTrace.Measure("web.interfaces");
                    try { return PreviewServer.LocalAddresses().ToArray(); }
                    catch { span.Fail(); throw; }
                });
                if (IsDisposed || Disposing) return;
                foreach (var ip in ips) interfaces.Items.Add(new Choice($"局域网    {ip}", ip));
                if (ips.Length == 0 && server is null) status.Text = "未发现局域网 IPv4 地址，可使用本机访问。";
            }
            catch (Exception e) when (e is NetworkInformationException or System.Net.Sockets.SocketException)
            { if (!IsDisposed) status.Text = "无法读取网络接口，可使用本机访问。"; }
        };
        toggle.Click += async (_, _) =>
        {
            if (busy || interfaces.SelectedItem is not Choice choice) return;
            if (server is null && !IPAddress.IsLoopback(choice.IP) &&
                MessageBox.Show(this, $"允许可信局域网通过 {choice.IP} 访问演示页面？\nHTTP 未加密。程序不会修改防火墙。",
                    "确认局域网分享", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            await ChangeAsync(server is null ? choice.IP : null);
        };
        copy.Click += (_, _) =>
        {
            if (server is null || busy) return;
            try { Clipboard.SetText(link.Text); status.Text = "已复制完整链接。刷新浏览器后需重新粘贴。"; }
            catch (System.Runtime.InteropServices.ExternalException)
            { link.Focus(); link.SelectAll(); status.Text = "剪贴板忙，请手动复制选中的链接。"; }
        };
        FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing || (!busy && server is null)) return;
            e.Cancel = true;
            closeAfterStop = true;
            if (!busy) BeginInvoke(new Action(async () => await ChangeAsync(null)));
        };
    }

    private static Label Line(string text) => new()
    {
        Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Text = text,
        ForeColor = Color.FromArgb(38, 65, 83), UseMnemonic = false
    };

    private static Button ActionButton(string text) => new()
    {
        Text = text, Size = new Size(130, 36), FlatStyle = FlatStyle.Flat, ForeColor = Color.FromArgb(0, 103, 97),
        BackColor = Color.White, Cursor = Cursors.Hand
    };

    private static async Task ReplaceAsync(IPAddress? address)
    {
        using (DebugTrace.Measure("web.lifetime.wait")) await Lifetime.WaitAsync().ConfigureAwait(false);
        try
        {
            var previous = server;
            server = null;
            if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
            if (address is not null && !shuttingDown)
                server = await PreviewServer.StartAsync(address).ConfigureAwait(false);
        }
        finally { Lifetime.Release(); }
    }

    private async Task ChangeAsync(IPAddress? address)
    {
        if (busy || IsDisposed) return;
        busy = true;
        toggle.Enabled = copy.Enabled = interfaces.Enabled = false;
        link.Clear();
        status.Text = address is null ? "正在停止分享…" : "正在开启访问…";
        string? error = null;
        try { await Task.Run(() => ReplaceAsync(address)); }
        catch (Exception e) { error = e.GetType().Name; PreviewLog.App.Record(PreviewEvent.WebError, error: e); }
        if (IsDisposed || Disposing) return;
        var current = server;
        link.Text = current?.Link ?? "";
        toggle.Text = current is null ? "开启访问" : "停止分享";
        interfaces.Enabled = current is null;
        copy.Enabled = current is not null;
        status.Text = error is not null ? $"操作未完成（{error}）。请关闭程序后重试。" :
            current is null ? "分享已停止。原链接已失效。" : "分享已开启。请复制链接，在浏览器中打开。";
        toggle.Enabled = true;
        busy = false;
        if (closeAfterStop)
        {
            if (current is not null) await ChangeAsync(null);
            else Close();
        }
    }

    internal static void Shutdown()
    {
        shuttingDown = true;
        try { Task.Run(() => ReplaceAsync(null)).GetAwaiter().GetResult(); }
        catch (Exception) { Environment.ExitCode = 1; }
    }
}
