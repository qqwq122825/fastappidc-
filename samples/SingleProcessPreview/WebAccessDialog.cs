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
    private const int DefaultPort = 8776;
    private readonly NumericUpDown portControl = new() { Name = "webPort", Minimum = 1, Maximum = 65535, Value = DefaultPort,
        Width = 82 };
    private readonly TextBox password = new() { Name = "webPassword", UseSystemPasswordChar = true, MaxLength = 64,
        Text = "mtx123", Width = 160 };
    private readonly TextBox link = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true,
        ScrollBars = ScrollBars.Vertical, WordWrap = true, BackColor = Color.White };
    private readonly Button toggle = ActionButton("开启访问"), copy = ActionButton("复制链接");
    private readonly Label status = Line("可在开启前修改访问密码。");
    private bool busy;
    private readonly DashboardForm? dashboard;

    private sealed record Choice(string Name, IPAddress IP)
    {
        public override string ToString() => Name;
    }

    internal static void ShowFor(Form owner)
    {
        if (window is { IsDisposed: false }) { if (!window.Visible) window.Show(owner); window.Activate(); return; }
        Form? root = owner;
        while (root is not null && root is not DashboardForm) root = root.Owner;
        window = new WebAccessDialog(root as DashboardForm);
        window.Show(owner);
    }

    private WebAccessDialog(DashboardForm? dashboard)
    {
        this.dashboard = dashboard;
        Text = "网页访问 · 仅限演示";
        Font = new Font("Microsoft YaHei UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(575, 468);
        MinimumSize = new Size(540, 505);
        BackColor = Color.White;
        MaximizeBox = false;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 8, ColumnCount = 1,
            Padding = new Padding(22, 12, 22, 14) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int h in new[] { 34, 40, 48, 66, 52, 62, 60 })
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, h));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(layout);
        var portRow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        portRow.Controls.Add(new Label { Text = "服务端口（内外共用）", AutoSize = true, Padding = new Padding(0, 4, 5, 0) });
        portRow.Controls.Add(portControl);
        layout.Controls.Add(portRow, 0, 0);
        interfaces.Items.Add(new Choice("仅本机    127.0.0.1", IPAddress.Loopback));
        interfaces.SelectedIndex = 0;
        layout.Controls.Add(interfaces, 0, 1);
        var credentials = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        credentials.Controls.Add(new Label { Text = "访问密码", AutoSize = true, Padding = new Padding(0, 6, 6, 0) });
        credentials.Controls.Add(password);
        credentials.Controls.Add(new Label { Text = "默认 mtx123，可在开启前修改", AutoSize = true, Padding = new Padding(5, 6, 0, 0) });
        layout.Controls.Add(credentials, 0, 2);
        layout.Controls.Add(Line("HTTP 未加密。登录后可以上传合成样例、控制任务并下载结果。请在可信网络使用。外部访问建议通过 VPN、SSH 转发或 TLS 反向代理。"), 0, 3);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        actions.Controls.AddRange([toggle, copy]);
        copy.Enabled = false;
        layout.Controls.Add(actions, 0, 4);
        layout.Controls.Add(link, 0, 5);
        layout.Controls.Add(status, 0, 6);
        layout.Controls.Add(Line("关闭设置后仍可访问。在此停止分享或退出程序，将注销全部浏览器会话。"), 0, 7);
        if (server is { } active)
        {
            link.Text = active.Address;
            toggle.Text = "停止分享";
            interfaces.Enabled = password.Enabled = portControl.Enabled = false;
            portControl.Value = new Uri(active.Address).Port;
            copy.Enabled = true;
            status.Text = "网页访问仍在运行。";
        }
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
                foreach (var ip in ips)
                {
                    int index = interfaces.Items.Add(new Choice($"{(PreviewServer.IsPrivateV4(ip) ? "局域网" : "外部网卡")}    {ip}", ip));
                    if (server?.Address.StartsWith($"http://{ip}:", StringComparison.Ordinal) == true)
                        interfaces.SelectedIndex = index;
                }
                if (ips.Length == 0 && server is null) status.Text = "未发现可分享的网卡 IPv4 地址，可使用本机访问。";
            }
            catch (Exception e) when (e is NetworkInformationException or System.Net.Sockets.SocketException)
            { if (!IsDisposed) status.Text = "无法读取网络接口，可使用本机访问。"; }
        };
        toggle.Click += async (_, _) =>
        {
            if (busy || interfaces.SelectedItem is not Choice choice) return;
            if (server is null && !IPAddress.IsLoopback(choice.IP) && !PreviewServer.IsPrivateV4(choice.IP) && password.Text == "mtx123")
            { status.Text = "向外部网卡开放前，请先修改默认密码。"; password.Focus(); return; }
            if (server is null && !IPAddress.IsLoopback(choice.IP) &&
                MessageBox.Show(this, $"允许通过 {choice.IP} 的访问者登录并控制本机离线模拟？\nHTTP 未加密。程序不会修改防火墙。",
                    "确认开放网卡访问", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            await ChangeAsync(server is null ? choice.IP : null);
        };
        copy.Click += (_, _) =>
        {
            if (server is null || busy) return;
            try { Clipboard.SetText(link.Text); status.Text = "已复制网址。在浏览器打开并输入访问密码。"; }
            catch (System.Runtime.InteropServices.ExternalException)
            { link.Focus(); link.SelectAll(); status.Text = "剪贴板忙，请手动复制选中的链接。"; }
        };
        FormClosing += (_, e) =>
        {
            if (e.CloseReason != CloseReason.UserClosing) return;
            // Sharing belongs to the process. Closing its settings must not disconnect browsers.
            e.Cancel = true;
            Hide();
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

    private static async Task ReplaceAsync(IPAddress? address, DashboardForm? dashboard = null, int port = DefaultPort, string password = "mtx123")
    {
        using (DebugTrace.Measure("web.lifetime.wait")) await Lifetime.WaitAsync().ConfigureAwait(false);
        try
        {
            var previous = server;
            server = null;
            if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
            if (address is not null && !shuttingDown)
                server = await PreviewServer.StartAsync(address, dashboard, port, password).ConfigureAwait(false);
        }
        finally { Lifetime.Release(); }
    }

    private async Task ChangeAsync(IPAddress? address)
    {
        if (busy || IsDisposed) return;
        int selectedPort = (int)portControl.Value;
        string selectedPassword = password.Text;
        if (address is not null && (string.IsNullOrWhiteSpace(selectedPassword) || System.Text.Encoding.UTF8.GetByteCount(selectedPassword) > 128))
        { status.Text = "请输入 1 至 64 个字符的密码，使用 UTF-8 编码时最多 128 字节。"; return; }
        busy = true;
        toggle.Enabled = copy.Enabled = interfaces.Enabled = password.Enabled = portControl.Enabled = false;
        link.Clear();
        status.Text = address is null ? "正在停止分享…" : "正在开启访问…";
        string? error = null;
        try { await Task.Run(() => ReplaceAsync(address, dashboard, selectedPort, selectedPassword)); }
        catch (Exception e)
        {
            error = "操作未完成。请检查网卡状态后重试。";
            for (Exception? cause = e; cause != null; cause = cause.InnerException)
            {
                if (cause is System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AddressAlreadyInUse } ||
                    cause is Microsoft.AspNetCore.Connections.AddressInUseException)
                { error = $"端口 {selectedPort} 已被占用。请更换端口或关闭占用它的服务，再重新开启访问。"; break; }
                if (cause is OperationCanceledException or TimeoutException) error = "网页服务操作超时，请稍后重试。";
            }
            PreviewLog.App.Record(PreviewEvent.WebError, error: e);
        }
        if (IsDisposed || Disposing) return;
        var current = server;
        link.Text = current?.Address ?? "";
        toggle.Text = current is null ? "开启访问" : "停止分享";
        interfaces.Enabled = password.Enabled = portControl.Enabled = current is null;
        copy.Enabled = current is not null;
        status.Text = error ?? (current is null ? "分享已停止。原登录会话已失效。" :
            address != null && !IPAddress.IsLoopback(address) ? $"其他设备可打开上方网址。本机也可打开 http://127.0.0.1:{selectedPort}/。" :
            "本机可打开上方网址，输入访问密码。");
        toggle.Enabled = true;
        busy = false;
    }

    internal static void Shutdown()
    {
        shuttingDown = true;
        try { Task.Run(() => ReplaceAsync(null)).GetAwaiter().GetResult(); }
        catch (Exception) { Environment.ExitCode = 1; }
    }
}
