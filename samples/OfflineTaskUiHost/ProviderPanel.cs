using System.Globalization;
using Node.Contracts.Ui;
using Node.Ui.Facade;

namespace OfflineTaskUiHost;

/// <summary>
/// 任务设置面板。字段与既有宿主一致：代理 API、协议、并发、低 IP 模式、
/// 重试、超时、公共头、设备次数与冷却、成功跳过、起始行。
/// </summary>
internal sealed class ProviderPanel : UserControl
{
    private readonly ProviderSettingsStore store;
    private readonly TextBox sourceUrl = new() { Dock = DockStyle.Fill, PlaceholderText = "粘贴代理提取 API" };
    private readonly ComboBox proxyKind = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown concurrency = Field(1, 8192, 3000);
    private readonly NumericUpDown retryCount = Field(0, 5, 3);
    private readonly NumericUpDown timeoutSeconds = Field(1, 60, 15);
    private readonly NumericUpDown publicHeaderReuse = Field(1, 1_000_000, 5);
    private readonly NumericUpDown deviceMaxUses = Field(1, 2_147_483_647, 29);
    private readonly NumericUpDown deviceCooldownSeconds = Field(0, 3600, 0);
    private readonly NumericUpDown startRow = Field(0, int.MaxValue, 0);
    private readonly NumericUpDown windowLimit = Field(0, SimulationOptions.MaximumWindow, 0);
    private readonly CheckBox lowIpMode = new() { Text = "低IP模式（默认开启）", AutoSize = true, Checked = true };
    private readonly CheckBox throughProxy = new() { Text = "公共头走代理", AutoSize = true, Checked = true };
    private readonly CheckBox skipSuccess = new() { Text = "成功账号自动跳过", AutoSize = true, Checked = true };
    private readonly CheckBox debugMode = new() { Text = "调试模式（额外记录设备/代理/请求轨迹）", AutoSize = true };
    private readonly Label status = new() { AutoSize = true, ForeColor = Color.FromArgb(74, 96, 114) };
    private readonly Button save = new() { Text = "保存接口", AutoSize = true };
    private readonly Button probe = new() { Text = "测试代理（拉取1个 SOCKS5 → Google）", AutoSize = true };

    internal event EventHandler<ProviderSettings>? SettingsSaved;

    internal ProviderPanel(ProviderSettingsStore store)
    {
        this.store = store;
        Dock = DockStyle.Fill;
        proxyKind.Items.AddRange(ProviderSettings.ProxyKinds.Cast<object>().ToArray());

        var form = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            AutoScroll = true,
            Padding = new Padding(12)
        };
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        Add(form, "代理 API", sourceUrl);
        Add(form, "代理协议", proxyKind);
        Add(form, "并发数", concurrency);
        Add(form, "账号请求重试(额外)", retryCount);
        Add(form, "每阶段超时/秒", timeoutSeconds);
        Add(form, "公共头使用次数", publicHeaderReuse);
        Add(form, "设备次数", deviceMaxUses);
        Add(form, "设备冷却/秒", deviceCooldownSeconds);
        Add(form, "从第几个开始（0=第1个）", startRow);
        Add(form, "前冲上限(0=自动)", windowLimit);
        Add(form, "", lowIpMode);
        Add(form, "", throughProxy);
        Add(form, "", skipSuccess);
        Add(form, "", debugMode);

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top };
        actions.Controls.Add(save);
        actions.Controls.Add(probe);
        actions.Controls.Add(status);
        form.Controls.Add(new Label { Text = "", AutoSize = true });
        form.Controls.Add(actions);

        Controls.Add(form);
        save.Click += (_, _) => Persist(notify: true);
        probe.Click += (_, _) => Probe();
        LoadSettings();
    }

    private static NumericUpDown Field(decimal min, decimal max, decimal value) => new()
    {
        Dock = DockStyle.Fill,
        Minimum = min,
        Maximum = max,
        Value = Math.Clamp(value, min, max),
        ThousandsSeparator = true
    };

    private static void Add(TableLayoutPanel form, string caption, Control control)
    {
        form.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        form.Controls.Add(new Label { Text = caption, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 8, 8, 0) });
        control.Margin = new Padding(0, 6, 0, 0);
        form.Controls.Add(control);
    }

    internal void LoadSettings()
    {
        var settings = store.Load();
        sourceUrl.Text = settings.SourceUrl;
        proxyKind.SelectedItem = settings.ProxyKind;
        if (proxyKind.SelectedIndex < 0) proxyKind.SelectedIndex = 0;
        concurrency.Value = Clamp(concurrency, settings.Concurrency);
        retryCount.Value = Clamp(retryCount, settings.RetryCount);
        timeoutSeconds.Value = Clamp(timeoutSeconds, settings.TimeoutSeconds);
        publicHeaderReuse.Value = Clamp(publicHeaderReuse, settings.PublicHeaderReuse);
        deviceMaxUses.Value = Clamp(deviceMaxUses, settings.DeviceMaxUses);
        deviceCooldownSeconds.Value = Clamp(deviceCooldownSeconds, settings.DeviceCooldownSeconds);
        startRow.Value = Clamp(startRow, (int)Math.Min(settings.StartRow, int.MaxValue));
        windowLimit.Value = Clamp(windowLimit, settings.MaxUnacknowledged ?? 0);
        lowIpMode.Checked = settings.LowIpMode;
        throughProxy.Checked = settings.PublicHeadersThroughProxy;
        skipSuccess.Checked = settings.SkipAfterAccountSuccess;
        debugMode.Checked = settings.DebugMode;
    }

    internal ProviderSettings Current() => new()
    {
        SourceUrl = sourceUrl.Text.Trim(),
        ProxyKind = proxyKind.SelectedItem as string ?? ProviderSettings.ProxyKinds[0],
        Concurrency = (int)concurrency.Value,
        RetryCount = (int)retryCount.Value,
        TimeoutSeconds = (int)timeoutSeconds.Value,
        PublicHeaderReuse = (int)publicHeaderReuse.Value,
        DeviceMaxUses = (int)deviceMaxUses.Value,
        DeviceCooldownSeconds = (int)deviceCooldownSeconds.Value,
        StartRow = (long)startRow.Value,
        MaxUnacknowledged = windowLimit.Value > 0 ? (int)windowLimit.Value : null,
        LowIpMode = lowIpMode.Checked,
        PublicHeadersThroughProxy = throughProxy.Checked,
        SkipAfterAccountSuccess = skipSuccess.Checked,
        DebugMode = debugMode.Checked
    };

    internal ProviderSettings Persist(bool notify)
    {
        var settings = Current();
        store.Save(settings);
        status.Text = $"配置已保存 {DateTime.Now:HH:mm:ss}";
        if (notify) SettingsSaved?.Invoke(this, settings);
        return settings;
    }

    private void Probe()
    {
        var settings = Current();
        try
        {
            settings.Validate();
            status.Text = settings.SourceUrl.Length == 0
                ? "未填写代理 API；请先保存接口。"
                : "接口格式有效；测试入口未启用。";
        }
        catch (Exception error)
        {
            status.Text = "配置无效：" + error.Message;
        }
    }

    private static decimal Clamp(NumericUpDown field, int value) =>
        Math.Clamp((decimal)value, field.Minimum, field.Maximum);
}
