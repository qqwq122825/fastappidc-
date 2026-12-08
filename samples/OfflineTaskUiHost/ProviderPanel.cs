using Node.Real.Facade;

namespace OfflineTaskUiHost;

/// <summary>代理与任务设置面板，字段与主界面一致。</summary>
internal sealed class ProviderPanel : UserControl
{
    private readonly ProviderSettingsStore store;
    private readonly TextBox sourceUrl = new() { Dock = DockStyle.Fill, PlaceholderText = "粘贴代理提取 API（明文）" };
    private readonly NumericUpDown concurrency = Field(1, 8192, 3000);
    private readonly NumericUpDown retryCount = Field(0, 5, 3);
    private readonly NumericUpDown timeoutSeconds = Field(1, 60, 15);
    private readonly NumericUpDown publicHeaderReuse = Field(1, 1_000_000, 5);
    private readonly NumericUpDown deviceMaxUses = Field(1, 2_147_483_647, 29);
    private readonly NumericUpDown deviceCooldownSeconds = Field(0, 3600, 0);
    private readonly NumericUpDown startRow = Field(0, int.MaxValue, 0);
    private readonly CheckBox lowIpMode = new() { Text = "低IP模式（默认开启）", AutoSize = true, Checked = true };
    private readonly CheckBox throughProxy = new() { Text = "公共头走代理", AutoSize = true, Checked = true };
    private readonly CheckBox skipSuccess = new() { Text = "成功账号自动跳过", AutoSize = true, Checked = true };
    private readonly CheckBox debugMode = new() { Text = "调试模式（额外记录设备/代理/请求轨迹）", AutoSize = true };
    private readonly Label status = new() { AutoSize = true, ForeColor = Color.FromArgb(74, 96, 114) };
    private readonly Button save = new() { Text = "保存接口", Width = 110 };
    private readonly Button probe = new() { Text = "测试代理（拉取1个 SOCKS5 → Google）", Width = 260 };

    internal ProviderPanel(ProviderSettingsStore store)
    {
        this.store = store;
        Dock = DockStyle.Fill;
        var column = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(12) };
        column.SizeChanged += (_, _) => { var w = Math.Max(240, column.ClientSize.Width - 30); foreach (Control c in column.Controls) c.Width = w; };

        Add(column, Heading("任务设置"));
        Add(column, Caption("代理 API"));
        sourceUrl.Height = 26; Add(column, sourceUrl);
        Add(column, save);
        Add(column, probe);
        Add(column, Hint("点击后：拉取1个 SOCKS5 → 访问 Google → 查询出口IP；不启动账号校验。"));

        Add(column, Caption("从第几个开始（0=第1个）")); Add(column, startRow);
        Add(column, Hint("填100即从第100个账号开始。"));
        Add(column, Caption("并发数")); Add(column, concurrency);
        Add(column, lowIpMode);
        Add(column, Hint("入口握手失败直接摘除；设备注册/公共头连续失败3次才摘除。活跃线程不受影响；业务503只换IP不删除。低IP目标200，多IP目标=并发。"));
        Add(column, Caption("账号请求重试（额外次数）")); Add(column, retryCount);
        Add(column, Caption("每阶段超时 / 秒")); Add(column, timeoutSeconds);
        Add(column, throughProxy);
        Add(column, Caption("公共头使用次数")); Add(column, publicHeaderReuse);
        Add(column, Caption("设备次数")); Add(column, deviceMaxUses);
        Add(column, Caption("设备冷却 / 秒（0关闭）")); Add(column, deviceCooldownSeconds);
        Add(column, skipSuccess);
        Add(column, debugMode);
        Add(column, status);

        Controls.Add(column);
        save.Click += (_, _) => Persist();
        probe.Click += (_, _) => Probe();
        LoadSettings();
    }

    private static Label Heading(string text) => new() { Text = text, AutoSize = true, Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold), ForeColor = Color.FromArgb(25, 48, 67) };
    private static Label Caption(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
    private static Label Hint(string text) => new() { Text = text, AutoSize = true, MaximumSize = new Size(360, 0), ForeColor = Color.FromArgb(74, 96, 114) };
    private static void Add(FlowLayoutPanel column, Control control) { control.Margin = new Padding(0, 3, 0, 2); column.Controls.Add(control); }
    private static NumericUpDown Field(decimal min, decimal max, decimal value) => new() { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), ThousandsSeparator = true };

    private void LoadSettings()
    {
        var s = store.Load();
        sourceUrl.Text = s.SourceUrl;
        concurrency.Value = Clamp(concurrency, s.Concurrency);
        retryCount.Value = Clamp(retryCount, s.RetryCount);
        timeoutSeconds.Value = Clamp(timeoutSeconds, s.TimeoutSeconds);
        publicHeaderReuse.Value = Clamp(publicHeaderReuse, s.PublicHeaderReuse);
        deviceMaxUses.Value = Clamp(deviceMaxUses, s.DeviceMaxUses);
        deviceCooldownSeconds.Value = Clamp(deviceCooldownSeconds, s.DeviceCooldownSeconds);
        startRow.Value = Clamp(startRow, (int)Math.Min(s.StartRow, int.MaxValue));
        lowIpMode.Checked = s.LowIpMode;
        throughProxy.Checked = s.PublicHeadersThroughProxy;
        skipSuccess.Checked = s.SkipAfterAccountSuccess;
        debugMode.Checked = s.DebugMode;
    }

    private void Persist()
    {
        var s = new ProviderSettings
        {
            SourceUrl = sourceUrl.Text.Trim(),
            Concurrency = (int)concurrency.Value,
            RetryCount = (int)retryCount.Value,
            TimeoutSeconds = (int)timeoutSeconds.Value,
            PublicHeaderReuse = (int)publicHeaderReuse.Value,
            DeviceMaxUses = (int)deviceMaxUses.Value,
            DeviceCooldownSeconds = (int)deviceCooldownSeconds.Value,
            StartRow = (long)startRow.Value,
            LowIpMode = lowIpMode.Checked,
            PublicHeadersThroughProxy = throughProxy.Checked,
            SkipAfterAccountSuccess = skipSuccess.Checked,
            DebugMode = debugMode.Checked
        };
        try { store.Save(s); status.Text = $"配置已保存 {DateTime.Now:HH:mm:ss}"; }
        catch (Exception error) { status.Text = "配置无效：" + error.Message; }
    }

    private void Probe()
    {
        try
        {
            var s = store.Load();
            status.Text = string.IsNullOrWhiteSpace(s.SourceUrl) ? "未填写代理 API。" : "接口格式有效。";
        }
        catch (Exception error) { status.Text = error.Message; }
    }

    private static decimal Clamp(NumericUpDown field, int value) => Math.Clamp((decimal)value, field.Minimum, field.Maximum);
}
