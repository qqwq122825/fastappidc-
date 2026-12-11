using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;
using Node.Contracts;

namespace Node.Host;

internal sealed partial class LauncherForm : Form
{
    private readonly Label status = new() { AutoSize = true, Text = "正在准备本机服务…", ForeColor = Color.DarkSlateBlue };
    private readonly Button settingsButton = new() { Text = "设置", AutoSize = true };
    private readonly Button openConsole = new() { Text = "打开网页", AutoSize = true, Enabled = false };
    private readonly TextBox sourceUrl = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = false, PlaceholderText = "粘贴代理提取 API（明文）" };
    private readonly NumericUpDown concurrency = new() { Minimum = 1, Maximum = int.MaxValue, Value = 20, Width = 120 };
    private readonly Button saveButton = new() { Text = "保存", AutoSize = true, Enabled = false };
    private readonly Label settingsResult = new() { AutoSize = true, MaximumSize = new Size(278, 0), ForeColor = Color.DimGray, Text = "" };
    private readonly Button testButton = new() { Text = "测试", AutoSize = true, Enabled = false };
    private readonly Label operationResult = new() { AutoSize = true, MaximumSize = new Size(278, 0), Text = "请选择TXT，点击开始验证。" };
    private readonly Label tableTitle = new() { AutoSize = true, Text = "Google 节点检查", Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold) };
    private readonly Label activity = new() { AutoSize = true, Text = "等待服务就绪", ForeColor = Color.DarkSlateBlue };
    private readonly DataGridView grid = new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
        RowHeadersVisible = false, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        BackgroundColor = Color.White, AutoGenerateColumns = false, AllowUserToResizeRows = false
    };
    private readonly Dictionary<string, DataGridViewRow> nodeRows = new(StringComparer.Ordinal);
    private readonly System.Windows.Forms.Timer activityTimer = new() { Interval = 1000 };
    private readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(150) };
    /// <summary>由宿主注入：启动进程内 Kestrel 并返回基地址。</summary>
    internal static Func<Task<string>>? StartLocalService;
    /// <summary>直连设置文件，不依赖本机服务；宿主注入。</summary>
    internal static Func<ProxyApiSettings>? LoadTaskSettings;
    internal static Func<ProxyApiSettings, string>? SaveTaskSettings;
    /// <summary>由宿主注入：停止进程内 Kestrel。</summary>
    internal static Func<Task>? StopLocalService;
    internal static Func<Task>? CloseLocalService;
    /// <summary>由宿主注入：把端口/密码/外部访问写入实际监听配置。</summary>
    internal static Action<int, string, bool>? SaveServiceSettings;
    private string adminKey = "", baseUrl = "", lastRunId = "", lastStatusStamp = "";
    private bool busy, saving, testPending, localNetworkBusy, allowClose, activityPolling;private int activityFailures;
    private bool contractPreview;
    private bool externalEnabled;
    private int externalPort = 8776;
    private string accessPassword = "mtx123";
    private ProxyKind proxyProtocol = ProxyKind.Socks5;
    private ActivitySnapshot? lastActivity;
    private CancellationTokenSource? testCancellation;

    public LauncherForm()
    {
        BuildDashboardLayout();
        InitializeNetworkSpeed();
        try{externalPort=new ProxyApiSettingsStore().Load("self").ListenPort;}catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or JsonException or ArgumentException){settingsResult.Text="无法读取全局配置，请检查 C:\\NodeController 权限或配置文件。";}
        mockConcurrency.ValueChanged+=(_,_)=>{if(lastDevicePool is not null)ShowDevicePool(lastDevicePool);RefreshPoolTargetHint();};
        lowIpMode.CheckedChanged+=(_,_)=>RefreshPoolTargetHint();
        lowIpPoolTarget.ValueChanged+=(_,_)=>RefreshPoolTargetHint();
        settingsButton.Click += async (_, _) => await ShowSettingsAsync();
        updateButton.Click += async (_, _) => await CheckForUpdatesAsync(true);
        openConsole.Click += (_, _) => OpenConsole();
        saveButton.Click += async (_, _) => { try { await SaveSettingsAsync(); } catch { } };
        testButton.Click += async (_, _) => await StartDataSimulationAsync();
        activityTimer.Tick += (_, _) => { Interlocked.Exchange(ref uiHeartbeat,Stopwatch.GetTimestamp()); _ = PollActivityAsync(); _ = PollDataFileAsync(); };
        activityTimer.Start(); Shown += async (_, _) => { if(!contractPreview){await StartAsync(false);_ = CheckForUpdatesAsync(false);} };
        FormClosing += OnFormClosing; FormClosed += (_, _) => { stallCaptureStop.Cancel(); activityTimer.Dispose(); http.Dispose(); };
        UpdateButtons();
    }

    private Label? poolTargetHint;
    private int PoolTargetValue() => lowIpMode.Checked ? (int)Math.Clamp(lowIpPoolTarget.Value, 1, 8192) : (int)mockConcurrency.Value;
    private string PoolTargetHintText() => lowIpMode.Checked
        ? $"低IP模式：IP池目标 {PoolTargetValue():N0} 个入口（默认200，可改到400等）。点“开始验证”即生效，不必先保存。"
        : $"多IP模式：IP池目标 = 并发数 {mockConcurrency.Value:N0}，此输入框不生效。";
    private void RefreshPoolTargetHint(){if(poolTargetHint is null||poolTargetHint.IsDisposed)return;poolTargetHint.Text=PoolTargetHintText();}
    private ProxyApiSettings CurrentSettings() => new()
    { SourceUrl = sourceUrl.Text.Trim(), ProxyKind = ProxyKind.Socks5, Concurrency = (int)mockConcurrency.Value,
        RetryCount = (int)retryCount.Value, TimeoutSeconds = (int)timeoutSeconds.Value,
        ListenPort=externalPort,StartRow=(long)startRow.Value,PublicHeadersThroughProxy=publicHeadersThroughProxy.Checked,PublicHeaderReuse=(int)publicHeaderReuse.Value,ProxyMaxUses=0,DeviceMaxUses=(int)deviceMaxUses.Value,DeviceCooldownSeconds=(int)deviceCooldownSeconds.Value,SkipAfterAccountSuccess=skipAfterAccountSuccess.Checked,LowIpMode=lowIpMode.Checked,LowIpPoolTarget=PoolTargetValue(),GatewayEndpoint=gatewayEndpoint.Text.Trim(),DebugMode=debugMode.Checked };

    private void UpdateButtons()
    {
        if (IsDisposed || Disposing) return;
        var running = !string.IsNullOrEmpty(baseUrl);
        var networkBusy = testPending || localNetworkBusy || lastActivity?.NetworkBusy == true;
        settingsButton.Enabled = !busy && !saving && !testPending && !updateBusy;
        updateButton.Enabled = !busy && !updateBusy;
        openConsole.Enabled = running && !busy;
        saveButton.Enabled = running && !busy && !saving && !fileStarting && !connectivityBusy && !updateBusy;saveTaskConfiguration.Enabled=saveButton.Enabled;
        proxyConnectivity.Enabled=running&&!busy&&!connectivityBusy&&!fileStarting&&currentDataFile?.State!="Running";
        testButton.Enabled = running && !busy && !saving && !connectivityBusy && !updateBusy && !viewingHistory && !clearingData && !fileInputFailed && !registeringFile && !fileStarting && !fileExporting && currentDataFile is { State: not "Running" };
        sourceUrl.Enabled = concurrency.Enabled = !busy && !saving && !networkBusy;
        retryCount.Enabled = timeoutSeconds.Enabled = !busy && !saving && !networkBusy;
        debugMode.Enabled=historyList.Enabled=!clearingData&&!registeringFile&&!fileExporting&&!fileStarting&&currentDataFile?.State!="Running";
        pauseTask.Enabled=running&&!fileStarting&&!viewingHistory&&currentDataFile is {State:"Running",Stopping:false};pauseTask.Text=currentDataFile?.Paused==true?"继续":"暂停";
        clearDataButton.Enabled=running&&!clearingData&&!registeringFile&&!fileExporting&&!fileStarting&&!busy&&currentDataFile?.State!="Running";
        if(clearingData)openDataFile.Enabled=false;else openDataFile.Enabled=running&&!updateBusy&&!registeringFile&&currentDataFile?.State!="Running";
        cancelBatch.Text=fileStarting?"取消启动":currentDataFile?.Stopping==true?"停止中":"终止任务";cancelBatch.Enabled = running && !busy && (dataResultsView ? activeExportId.Length > 0 || fileStarting || (!fileExporting && currentDataFile is {State:"Running",Stopping:false}) : !testPending && localNetworkBusy);
        gatewayEndpoint.Enabled=!clearingData&&!fileStarting&&currentDataFile?.State!="Running";
        startRow.Enabled=lowIpMode.Enabled=lowIpPoolTarget.Enabled=publicHeadersThroughProxy.Enabled=publicHeaderReuse.Enabled=skipAfterAccountSuccess.Enabled=deviceCooldownSeconds.Enabled=deviceMaxUses.Enabled=!clearingData&&!fileStarting&&currentDataFile?.State!="Running";
        refreshBatch.Enabled = running && !busy;
    }

    private Func<string,object?,object?>? contractApi;
    /// <summary>由宿主注入：进程内路由，直接调用 facade，不走 HTTP。返回值为对象，内部按 JSON 还原成 T。</summary>
    internal static Func<string, HttpMethod, object?, CancellationToken, Task<object?>>? InProcessRoute;
    private async Task<T?> ApiAsync<T>(string path, HttpMethod? method = null, object? body = null, CancellationToken token = default)
    {
        if(contractApi is not null)return (T?)contractApi(path,body);
        if (InProcessRoute is not null)
        {
            var routed = await InProcessRoute(path, method ?? HttpMethod.Get, body, token).ConfigureAwait(true);
            if (routed is null) return default;
            // 同类型直接返回：每秒一次的轮询不该在 UI 线程上多做一次 JSON 往返。
            if (routed is T direct) return direct;
            var jsonText = JsonSerializer.Serialize(routed, json);
            return JsonSerializer.Deserialize<T>(jsonText, json);
        }
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);
        var longOperation=path=="/proxy-api/connectivity"||path=="/files/local"||path.EndsWith("/simulate",StringComparison.Ordinal);
        deadline.CancelAfter(TimeSpan.FromSeconds(longOperation?150:25));token=deadline.Token;
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, baseUrl.TrimEnd('/') + path);
        request.Headers.Add("X-Node-Token", adminKey); request.Headers.Add("X-Node-Client", "native");
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
        {
            if((path=="/files/local"||path=="/local-file-open")&&response.StatusCode==HttpStatusCode.BadRequest)
            {
                var error=await response.Content.ReadFromJsonAsync<JsonElement>(json,token);
                if(error.TryGetProperty("error",out var message))throw new HttpRequestException(message.GetString());
            }
            throw new HttpRequestException($"后台拒绝操作（HTTP {(int)response.StatusCode}）；请检查 API 配置或等待当前任务结束。");
        }
        if (response.StatusCode == HttpStatusCode.NoContent) return default;
        return await response.Content.ReadFromJsonAsync<T>(json, token);
    }

    private async Task LoadSettingsAsync()
    {
        var settings = LoadTaskSettings is not null ? LoadTaskSettings() : await ApiAsync<ProxyApiSettings>("/proxy-api/settings");
        if (settings is null || IsDisposed || Disposing) return;
        sourceUrl.Text = settings.SourceUrl; proxyProtocol = settings.ProxyKind;
        mockConcurrency.Value = Math.Clamp(settings.Concurrency, 1, 8192);
        retryCount.Value = Math.Clamp(settings.RetryCount, 0, 5); timeoutSeconds.Value = Math.Clamp(settings.TimeoutSeconds, 1, 60);
        startRow.Value=settings.StartRow;publicHeadersThroughProxy.Checked=settings.PublicHeadersThroughProxy;publicHeaderReuse.Value=settings.PublicHeaderReuse;deviceMaxUses.Value=settings.DeviceMaxUses;deviceCooldownSeconds.Value=settings.DeviceCooldownSeconds;skipAfterAccountSuccess.Checked=settings.SkipAfterAccountSuccess;lowIpMode.Checked=settings.LowIpMode;lowIpPoolTarget.Value=Math.Clamp(settings.LowIpPoolTarget<=0?FileSimulationRequest.DefaultLowIpPoolTarget:settings.LowIpPoolTarget,1,8192);RefreshPoolTargetHint();gatewayEndpoint.Text=settings.GatewayEndpoint??"";debugMode.Checked=settings.DebugMode;
    }

    private async Task SaveSettingsAsync(bool showResult = true)
    {
        if (saving) return;
        if (SaveTaskSettings is null && (busy || string.IsNullOrEmpty(baseUrl))) return;
        saving = true; UpdateButtons(); var expectedUrl = baseUrl;
        try
        {
            if (SaveTaskSettings is not null)
            {
                var path = SaveTaskSettings(CurrentSettings());
                if (!IsDisposed && showResult) settingsResult.Text = "配置已保存到 " + path + "；未提取代理、未启动验证。";
                return;
            }
            var saved=await ApiAsync<JsonElement>("/proxy-api/settings", HttpMethod.Post, CurrentSettings());
            if (baseUrl == expectedUrl && !IsDisposed && showResult) settingsResult.Text = "配置已保存；未提取代理、未启动验证。"+(saved.TryGetProperty("directory",out var location)?" 目录："+location.GetString():"");
        }
        catch { if (baseUrl == expectedUrl && !IsDisposed) settingsResult.Text = "保存失败，请检查 C:\\NodeController 写入权限及参数；未发起提取。"; throw; }
        finally { saving = false; UpdateButtons(); }
    }

    private async Task TestAsync()
    {
        if (fileExporting || busy || saving || testPending || localNetworkBusy || lastActivity?.NetworkBusy == true || string.IsNullOrEmpty(baseUrl)) return;
        var settings = CurrentSettings();
        if (string.IsNullOrWhiteSpace(settings.SourceUrl))
        { MessageBox.Show(this, "请填写代理提取 API。", "缺少 API"); return; }
        SetResultsView(false); testPending = true; localNetworkBusy = true; UpdateButtons(); var expectedUrl = baseUrl;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(25)); testCancellation = cancellation;
        try
        {
            operationResult.Text = "API 仅提取一次；节点按当前重试与超时设置检查…"; activity.Text = "准备中 · 正在提取节点";
            var result = await ApiAsync<ProxyApiTestResponse>("/proxy-api/test", HttpMethod.Post, settings, cancellation.Token);
            if (baseUrl != expectedUrl || IsDisposed || Disposing || result is null) return;
            if (result.Outcome == "Started" && result.Snapshot is not null)
            {
                localNetworkBusy = true;
                operationResult.Text = $"已启动本次 {result.Snapshot.Total} 个节点检查；不循环补测。";
                ApplySnapshot(result.Snapshot);
            }
            else
            {
                localNetworkBusy = false;
                operationResult.Text = result.Outcome == "WhitelistRequired"
                    ? $"供应商白名单未授权。提示 IP：{(result.RequiredIp.Length > 0 ? result.RequiredIp : "未提供")}；未发起 Google 检查。"
                    : $"{result.Message}\n未发起 Google 检查。";
                activity.Text = "未启动检查 · " + result.Outcome;
            }
        }
        catch (OperationCanceledException)
        { localNetworkBusy = false; if (!IsDisposed && baseUrl == expectedUrl) operationResult.Text = "等待超时；不自动重试，请查看右侧后台状态。"; }
        catch
        { localNetworkBusy = false; if (!IsDisposed && baseUrl == expectedUrl) operationResult.Text = "未能启动测试，请检查 API、服务状态或当前任务。"; }
        finally { testCancellation = null; testPending = false; UpdateButtons(); }
    }

    private async Task PollActivityAsync()
    {
        if (activityPolling || busy || string.IsNullOrEmpty(baseUrl) || IsDisposed) return;
        activityPolling = true; var expectedUrl = baseUrl;
        try
        {
            var snapshot = await ApiAsync<ActivitySnapshot>("/activity");
            if (baseUrl != expectedUrl || IsDisposed || Disposing || snapshot is null) return;
            activityFailures=0;lastActivity = snapshot; if (!testPending) localNetworkBusy = snapshot.NetworkBusy;
            var source = snapshot.NetworkClient == "Native" ? "本机 EXE" : "网页";
            activity.Text = snapshot.NetworkBusy
                ? snapshot.NetworkState == "Extracting" ? $"{source} · 正在提取节点…" : $"{source} · {StateText(snapshot.NetworkState)}"
                : snapshot.CpuBusy ? "后台计算进行中" : snapshot.FileBusy ? "数据文件解析进行中（代理任务独立）" : "任务状态：空闲";
            // Keep the pool refresh on the same single-pending 1000ms polling chain,
            // but only show Snapshot.ProxyNodes, never the accumulated old pool.
            // Data-only UI: never poll or render legacy Google/proxy-check results.
            if (baseUrl != expectedUrl || IsDisposed || Disposing) return;

            UpdateButtons();
            await PollControllerUpdateAsync(snapshot);
        }
        catch { if (baseUrl == expectedUrl && !IsDisposed && !Disposing && ++activityFailures>=3) activity.Text = "连续3次无法刷新本机后端状态；扫描或任务会自动继续重试连接"; }
        finally { activityPolling = false; }
    }

    private static string StateText(string state) => state switch
    {
        "Extracting" => "正在提取节点", "Running" => "检查进行中", "CheckingExitIp" => "查询出口中",
        "Completed" => "检查完成", "Failed" => "检查结束（有失败）", "Cancelled" => "已取消",
        "Cancelling" => "取消中", "EnvironmentLimited" => "上游限制，已停止后续检查", _ => state
    };

    private DataGridViewRow? EnsureRow(ProxyKind kind, string address)
    {
        if (kind == ProxyKind.Direct || string.IsNullOrWhiteSpace(address)) return null;
        var key = ((int)kind) + "|" + address;
        if (nodeRows.TryGetValue(key, out var existing)) return existing;
        var index = grid.Rows.Add((nodeRows.Count + 1).ToString(), kind == ProxyKind.Http ? "HTTP" : "SOCKS5", address, "待检查", "—", "—", "—", "尚无本次结果");
        var row = grid.Rows[index]; nodeRows.Add(key, row); return row;
    }

    private void ApplySnapshot(RunSnapshot snapshot)
    {
        if (dataResultsView) { dashboardSnapshot = snapshot; return; }
        var stamp = JsonSerializer.Serialize(snapshot, json);
        if (stamp == lastStatusStamp) return;
        lastStatusStamp = stamp;
        if (snapshot.RunId != lastRunId)
        {
            lastRunId = snapshot.RunId; nodeRows.Clear(); grid.Rows.Clear();
            foreach (var node in snapshot.ProxyNodes) EnsureRow(node.ProxyKind, node.Address);
        }
        var terminal = snapshot.State is "Completed" or "Failed" or "Cancelled" or "EnvironmentLimited";
        if (terminal && !testPending) localNetworkBusy = false;
        tableTitle.Text = "最近结果";
        activity.Text = $"{StateText(snapshot.State)} · 并发 {snapshot.Concurrency} · 在途 {snapshot.InFlight} · 峰值 {snapshot.PeakInFlight}";
        foreach (var result in snapshot.Results)
        {
            var row = EnsureRow(result.ProxyKind, result.ProxyAddress); if (row is null) continue;
            void Cell(string name, string value)
            { if (!string.Equals(row.Cells[name].Value?.ToString(), value, StringComparison.Ordinal)) row.Cells[name].Value = value; }
            Cell("number", result.Index.ToString());
            var google = result.Outcome switch
            {
                "Success" => "成功", "ExitIpFailed" => "成功", "EnvironmentLimited" => "上游限制",
                "Cancelled" => "已取消", _ => "失败"
            };
            Cell("google", google); Cell("http", result.StatusCode?.ToString() ?? "—");
            Cell("exit", result.ExitIp.Length > 0 ? result.ExitIp : "—"); Cell("elapsed", $"{result.ElapsedMs} ms");
            var note = string.Join("；", new[] { result.Error, result.ExitIpError }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct());
            if (note.Length == 0) note = result.Outcome == "Success" ? "Google HTTP 200；出口独立查询" : result.Outcome;
            if (result.GoogleAttempts > 1 || result.ExitAttempts > 1) note = $"尝试 Google {result.GoogleAttempts} / 出口 {result.ExitAttempts} 次；" + note;
            Cell("note", note);
        }
        ApplyDashboardSnapshot(snapshot);
    }

    private async Task ShowSettingsAsync()
    {
        using var dialog = new Form
        {
            Text = "设置", StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false, ClientSize = new Size(470, 500), Font = Font, AutoScaleMode = AutoScaleMode.Dpi
        };
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 2, RowCount = 7 };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 125)); content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var enableHttp = new CheckBox { Text = "允许外部 HTTP 访问", Checked = externalEnabled, AutoSize = true };
        var port = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = externalPort, Width = 120 };
        var password = new TextBox { Text = accessPassword, UseSystemPasswordChar = true, Dock = DockStyle.Fill };
        void Field(int row, string text, Control control)
        {
            content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            content.Controls.Add(new Label { Text = text, AutoSize = true, Padding = new Padding(0, 6, 0, 0), Margin = new Padding(0, 8, 8, 0) }, 0, row);
            control.Margin = new Padding(0, 8, 0, 0); content.Controls.Add(control, 1, row);
        }
        content.Controls.Add(enableHttp, 0, 0); content.SetColumnSpan(enableHttp, 2); content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        Field(1, "服务端口（内外共用）", port); Field(2, "访问密码", password);
        var note = new Label
        {
            AutoSize = true, MaximumSize = new Size(420, 0), ForeColor = Color.DimGray, Margin = new Padding(0, 18, 0, 0),
            Text = "本地和外部共用上述端口；关闭外部仅监听127.0.0.1。外部 HTTP 不加密，仅适合可信网络；本程序不会开放防火墙。应用将显式重启服务，终止当前任务。"
        };
        content.Controls.Add(note, 0, 3); content.SetColumnSpan(note, 2); content.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var footer = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 20, 0, 0) };
        var apply = new Button { Text = "应用并重启服务", AutoSize = true };
        var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        var stop = new Button { Text = "停止服务", AutoSize = true, Enabled = !string.IsNullOrEmpty(baseUrl), DialogResult = DialogResult.Abort };
        apply.Click += (_, _) =>
        {
            if (enableHttp.Checked && string.IsNullOrWhiteSpace(password.Text))
            { MessageBox.Show(dialog, "请设置访问密码。", "缺少访问密码"); return; }
            dialog.DialogResult = DialogResult.OK; dialog.Close();
        };
        footer.Controls.Add(apply); footer.Controls.Add(cancel); footer.Controls.Add(stop);
        content.Controls.Add(footer, 0, 4); content.SetColumnSpan(footer, 2); dialog.Controls.Add(content); dialog.CancelButton = cancel;
        enableHttp.CheckedChanged += (_, _) => { password.Enabled = enableHttp.Checked;port.Enabled=true; };
        password.Enabled = enableHttp.Checked;port.Enabled=true;
        var choice = dialog.ShowDialog(this);
        if (choice == DialogResult.Abort)
        {
            if (MessageBox.Show(this, "停止服务会终止正在执行的任务，确定停止？", "停止服务", MessageBoxButtons.YesNo) == DialogResult.Yes) await StopAsync();
            return;
        }
        if (choice != DialogResult.OK) return;
        if (!string.IsNullOrEmpty(baseUrl) && MessageBox.Show(this, "应用设置将停止并重启当前服务，正在执行的任务也会终止。确定继续？", "应用并重启", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        var pending = CurrentSettings() with { ProxyKind = ProxyKind.Socks5,ListenPort=(int)port.Value };
        externalEnabled = enableHttp.Checked; externalPort = (int)port.Value; accessPassword = password.Text;
        SaveServiceSettings?.Invoke(externalPort, accessPassword, externalEnabled);
        proxyProtocol = pending.ProxyKind;
        if (!string.IsNullOrEmpty(baseUrl))
        {
            try { await SaveSettingsAsync(false); }
            catch { MessageBox.Show(this, "代理协议未能保存，未重启服务；请等待任务结束后重试。", "设置未应用"); return; }
        }
        await StartAsync(externalEnabled);
        if (!string.IsNullOrEmpty(baseUrl))
        {
            sourceUrl.Text = pending.SourceUrl; concurrency.Value = pending.Concurrency; proxyProtocol = pending.ProxyKind;
            retryCount.Value = pending.RetryCount; timeoutSeconds.Value = pending.TimeoutSeconds;
            try { await SaveSettingsAsync(false); } catch { }
        }
    }

    private async Task StartAsync(bool external)
    {
        if (busy) return;
        RunLog.Info("service","start-request",external?"mode=external":"mode=local");
        busy = true; UpdateButtons();
        try
        {
            await StopCoreAsync(); status.Text = "正在启动服务…";
            adminKey = accessPassword;
            var url = StartLocalService is null ? "" : await StartLocalService();
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var endpoint)) throw new InvalidOperationException("服务启动失败。");
            baseUrl = url;
            status.Text = $"服务运行中 · v{Node.Contracts.HealthInfo.CurrentVersion} · {baseUrl.TrimEnd('/')} · PID {Environment.ProcessId} · {(external ? $"外部 HTTP :{externalPort}" : "仅本机")}";
            RunLog.Info("service","ready",$"pid={Environment.ProcessId} port={endpoint.Port} mode={(external?"external":"local")}");
            await LoadSettingsAsync(); operationResult.Text = "请选择TXT，点击开始验证。";
        }
        catch (Exception error)
        {
            RunLog.Error("service","start-failed",error);
            await StopCoreAsync(); status.Text = "服务启动失败";
            MessageBox.Show(this, DisplayText(error.Message), "启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { busy = false; UpdateButtons(); }
    }

    private void OpenConsole()
    {
        if (string.IsNullOrEmpty(baseUrl)) return;
        try { Process.Start(new ProcessStartInfo(baseUrl.TrimEnd('/') + "/#token=" + Uri.EscapeDataString(adminKey)) { UseShellExecute = true }); }
        catch { MessageBox.Show(this, "无法打开默认浏览器，请检查系统浏览器设置。", "打开网页失败"); }
    }

    private async Task StopCoreAsync()
    {
        testCancellation?.Cancel();
        if (StopLocalService is not null) await StopLocalService();
        baseUrl = ""; adminKey = ""; categoryPreviewCache.Clear(); previewCacheTask="";
        lastDevicePool=null;lastDevicePoolAt=0;devicePoolStatus.Text="当前设备池：等待服务启动。";
    }

    private async Task StopAsync()
    {
        if (busy) return;
        busy = true; UpdateButtons();
        try { await StopCoreAsync(); status.Text = "服务已停止 · 可在设置中重启"; }
        finally { busy = false; UpdateButtons(); }
    }

    private async void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        if (closingLocal) return; // Repeated clicks share this one drain.
        closingLocal = true;
        fileStartCancellation?.Cancel();
        testCancellation?.Cancel();
        activityTimer.Stop();
        try
        {
            // No confirmation dialog, countdown, five-second delay or forced kill.
            // Let an already-started local operation return before taking the drain
            // snapshot. Waiting yields to the message pump; it never blocks the UI.
            while (busy || saving || updateBusy || fileStarting || registeringFile || clearingData)
            {
                status.Text = "当前工作完成后自动退出…";
                await Task.Delay(25);
            }
            busy = true; UpdateButtons();
            // 关窗口前再落一次配置：即使没点“保存任务配置”，下次打开也不会丢。
            try { SaveTaskSettings?.Invoke(CurrentSettings()); } catch (Exception error) { RunLog.Error("settings", "close-save-failed", error); }
            var pending = CloseLocalService?.Invoke() ?? StopCoreAsync();
            if (!pending.IsCompleted) status.Text = "正在完成在途工作，完成后自动退出…";
            await pending;
            allowClose = true; Close();
        }
        catch (Exception error)
        {
            RunLog.Error("service", "shutdown-incomplete", error);
            status.Text = "工作收尾／保存失败，未退出；请检查磁盘与权限后重试。";
            activityTimer.Start();
        }
        finally { closingLocal = false; busy = false; if (!IsDisposed) UpdateButtons(); }
    }
    private bool closingLocal;
}
