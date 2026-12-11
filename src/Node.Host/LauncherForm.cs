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
    private readonly System.Windows.Forms.Timer activityTimer = new() { Interval = 500 };
    private readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(150) };
    private Process? child;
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
        try{externalPort=new ProxyApiSettingsStore().Load("self").ListenPort;}catch(Exception error)when(error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or JsonException or ArgumentException){settingsResult.Text="无法读取全局配置，请检查 C:\\NodeController 权限或配置文件。";}
        mockConcurrency.ValueChanged+=(_,_)=>{if(lastDevicePool is not null)ShowDevicePool(lastDevicePool);};
        settingsButton.Click += async (_, _) => await ShowSettingsAsync();
        updateButton.Click += async (_, _) => await CheckForUpdatesAsync(true);
        openConsole.Click += (_, _) => OpenConsole();
        saveButton.Click += async (_, _) => { try { await SaveSettingsAsync(); } catch { } };
        testButton.Click += async (_, _) => await StartDataSimulationAsync();
        activityTimer.Tick += async (_, _) => { Interlocked.Exchange(ref uiHeartbeat,Stopwatch.GetTimestamp()); await PollActivityAsync(); await PollDataFileAsync(); };
        activityTimer.Start(); Shown += async (_, _) => { if(!contractPreview){await StartAsync(false);_ = CheckForUpdatesAsync(false);} };
        FormClosing += OnFormClosing; FormClosed += (_, _) => { stallCaptureStop.Cancel(); activityTimer.Dispose(); http.Dispose(); };
        UpdateButtons();
    }

    private ProxyApiSettings CurrentSettings() => new()
    { SourceUrl = sourceUrl.Text.Trim(), ProxyKind = ProxyKind.Socks5, Concurrency = (int)mockConcurrency.Value,
        RetryCount = (int)retryCount.Value, TimeoutSeconds = (int)timeoutSeconds.Value,
        ListenPort=externalPort,StartRow=(long)startRow.Value,PublicHeadersThroughProxy=publicHeadersThroughProxy.Checked,PublicHeaderReuse=(int)publicHeaderReuse.Value,ProxyMaxUses=0,DeviceMaxUses=(int)deviceMaxUses.Value,DeviceCooldownSeconds=(int)deviceCooldownSeconds.Value,SkipAfterAccountSuccess=skipAfterAccountSuccess.Checked,LowIpMode=lowIpMode.Checked,LowIpPoolTarget=lowIpMode.Checked?(int)Math.Clamp(lowIpPoolTarget.Value,1,8192):(int)mockConcurrency.Value,DebugMode=debugMode.Checked };

    private void UpdateButtons()
    {
        if (IsDisposed || Disposing) return;
        var running = child is { HasExited: false };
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
        historyButton.Enabled=running&&!clearingData;pauseTask.Enabled=running&&!fileStarting&&!viewingHistory&&currentDataFile is {State:"Running",Stopping:false};pauseTask.Text=currentDataFile?.Paused==true?"继续":"暂停";
        clearDataButton.Enabled=running&&!clearingData&&!registeringFile&&!fileExporting&&!fileStarting&&!busy&&currentDataFile?.State!="Running";
        if(clearingData)openDataFile.Enabled=false;else openDataFile.Enabled=running&&!updateBusy&&!registeringFile&&currentDataFile?.State!="Running";
        cancelBatch.Text=fileStarting?"取消启动":currentDataFile?.Stopping==true?"停止中":"终止任务";cancelBatch.Enabled = running && !busy && (dataResultsView ? activeExportId.Length > 0 || fileStarting || (!fileExporting && currentDataFile is {State:"Running",Stopping:false}) : !testPending && localNetworkBusy);
        startRow.Enabled=lowIpMode.Enabled=lowIpPoolTarget.Enabled=publicHeadersThroughProxy.Enabled=publicHeaderReuse.Enabled=skipAfterAccountSuccess.Enabled=deviceCooldownSeconds.Enabled=deviceMaxUses.Enabled=!clearingData&&!fileStarting&&currentDataFile?.State!="Running";
        refreshBatch.Enabled = running && !busy;
    }

    private Func<string,object?,object?>? contractApi;
    private async Task<T?> ApiAsync<T>(string path, HttpMethod? method = null, object? body = null, CancellationToken token = default)
    {
        if(contractApi is not null)return (T?)contractApi(path,body);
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
        var settings = await ApiAsync<ProxyApiSettings>("/proxy-api/settings");
        if (settings is null || IsDisposed || Disposing) return;
        sourceUrl.Text = settings.SourceUrl; proxyProtocol = settings.ProxyKind;
        mockConcurrency.Value = Math.Clamp(settings.Concurrency, 1, 8192);
        retryCount.Value = Math.Clamp(settings.RetryCount, 0, 5); timeoutSeconds.Value = Math.Clamp(settings.TimeoutSeconds, 1, 60);
        startRow.Value=settings.StartRow;publicHeadersThroughProxy.Checked=settings.PublicHeadersThroughProxy;publicHeaderReuse.Value=settings.PublicHeaderReuse;deviceMaxUses.Value=settings.DeviceMaxUses;deviceCooldownSeconds.Value=settings.DeviceCooldownSeconds;skipAfterAccountSuccess.Checked=settings.SkipAfterAccountSuccess;lowIpMode.Checked=settings.LowIpMode;lowIpPoolTarget.Value=Math.Clamp(settings.LowIpPoolTarget<=0?FileSimulationRequest.DefaultLowIpPoolTarget:settings.LowIpPoolTarget,1,8192);debugMode.Checked=settings.DebugMode;
    }

    private async Task SaveSettingsAsync(bool showResult = true)
    {
        if (busy || saving || string.IsNullOrEmpty(baseUrl)) return;
        saving = true; UpdateButtons(); var expectedUrl = baseUrl;
        try
        {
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
            // Keep the pool refresh on the same single-pending 500ms polling chain,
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
        var stop = new Button { Text = "停止服务", AutoSize = true, Enabled = child is { HasExited: false }, DialogResult = DialogResult.Abort };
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
        if (child is { HasExited: false } && MessageBox.Show(this, "应用设置将停止并重启当前服务，正在执行的任务也会终止。确定继续？", "应用并重启", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
        var pending = CurrentSettings() with { ProxyKind = ProxyKind.Socks5,ListenPort=(int)port.Value };
        externalEnabled = enableHttp.Checked; externalPort = (int)port.Value; accessPassword = password.Text;
        proxyProtocol = pending.ProxyKind;
        if (child is { HasExited: false })
        {
            try { await SaveSettingsAsync(false); }
            catch { MessageBox.Show(this, "代理协议未能保存，未重启服务；请等待任务结束后重试。", "设置未应用"); return; }
        }
        await StartAsync(externalEnabled);
        if (child is { HasExited: false })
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
            await StopCoreAsync(); status.Text = "正在启动 C# 后端…";
            adminKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("找不到当前 EXE 路径。");
            var info = new ProcessStartInfo(processPath)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            info.ArgumentList.Add("--serve");info.ArgumentList.Add("--port");info.ArgumentList.Add(externalPort.ToString()); info.Environment["NODE_HOST_TOKEN"] = adminKey;
            if (external)
            {
                info.ArgumentList.Add("--external");
                info.Environment["NODE_REMOTE_USERS"] = JsonSerializer.Serialize(new Dictionary<string, string> { ["self"] = accessPassword });
            }
            else info.Environment.Remove("NODE_REMOTE_USERS");
            child = Process.Start(info) ?? throw new InvalidOperationException("无法启动 C# 后端。");
            var errorRead = child.StandardError.ReadToEndAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            while (true)
            {
                var line = await child.StandardOutput.ReadLineAsync(deadline.Token);
                if (line is null) throw new InvalidOperationException("后端启动失败：" + await errorRead);
                if (!line.StartsWith("READY ", StringComparison.Ordinal)) continue;
                using var ready = JsonDocument.Parse(line[6..]);
                baseUrl = ready.RootElement.GetProperty("url").GetString() ?? "";
                if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var endpoint) || !IPAddress.TryParse(endpoint.Host, out var address) || !IPAddress.IsLoopback(address))
                    throw new InvalidOperationException("后端返回的控制地址不是本机回环地址。");
                status.Text = $"服务运行中 · {HealthInfo.CurrentBuild} · {baseUrl} · PID {child.Id} · {(external ? $"外部 HTTP :{externalPort}" : "仅本机")}";
                RunLog.Info("service","ready",$"pid={child.Id} port={endpoint.Port} mode={(external?"external":"local")}");
                _ = child.StandardOutput.ReadToEndAsync(); break;
            }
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
        testCancellation?.Cancel(); var process = child; if (process is null) return;
        try
        {
            if (!process.HasExited && !string.IsNullOrEmpty(baseUrl))
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl.TrimEnd('/') + "/shutdown");
                request.Headers.Add("X-Node-Token", adminKey); using var response = await http.SendAsync(request);
            }
            if (!process.HasExited)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)); await process.WaitForExitAsync(deadline.Token);
            }
        }
        catch
        {
            // Only the exact backend process started by this launcher is owned here.
            if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
        }
        finally
        {
            RunLog.Info("service","stopped",$"pid={process.Id}");
            process.Dispose(); child = null; baseUrl = ""; adminKey = "";categoryPreviewCache.Clear();previewCacheTask="";
            lastDevicePool=null;lastDevicePoolAt=0;devicePoolStatus.Text="当前设备池：等待服务启动。";
            nodeRows.Clear(); grid.Rows.Clear(); lastRunId = lastStatusStamp = "";
            localNetworkBusy = testPending = false; lastActivity = null;activityFailures=0;
            tableTitle.Text = "结果"; activity.Text = "服务已停止";
        }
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
        if (busy || saving || updateBusy) { e.Cancel = true; return; }
        if (child is { HasExited: false })
        {
            e.Cancel = true;
            if (MessageBox.Show(this, "退出将停止服务和正在运行的任务，确定退出？", "停止服务并退出", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            await StopAsync(); allowClose = true; Close();
        }
        else allowClose = true;
    }
}

