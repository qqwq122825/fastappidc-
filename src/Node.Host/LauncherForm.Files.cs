using System.Diagnostics;
using System.Drawing;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows.Forms;
using Node.Contracts;

namespace Node.Host;

internal sealed partial class LauncherForm
{
    private readonly Button openDataFile = new() { Text = "打开数据 TXT", AutoSize = true };
    private readonly Label dataDropZone = new() { Text = "拖入1个TXT文件", Height = 38, TextAlign = ContentAlignment.MiddleCenter, BorderStyle = BorderStyle.FixedSingle, AllowDrop = true, ForeColor = Color.SlateGray };
    private Button fileSimulate => testButton;
    private readonly CheckBox mockProxyFlow = new() { Text = "连接代理（SOCKS5）", AutoSize = true, Checked = true };
    private readonly Label proxyPoolInfo = new() { Text = "IP池：每批请求1000个入口，首批即用；并发平均分配到入口，同一IP可同时多路使用。", AutoSize = true, MaximumSize = new Size(285,0), ForeColor=Color.SlateGray };
    private readonly NumericUpDown mockConcurrency = new() { Minimum = 1, Maximum = 8192, Value = 2000, Width = 120, AccessibleName = "并发数" };
    private readonly NumericUpDown startRow=new(){Minimum=0,Maximum=int.MaxValue,Value=0,Width=120,AccessibleName="从第几个开始（0=第1个）"};
    private readonly CheckBox publicHeadersThroughProxy=new(){Text="公共头走代理",AutoSize=true,Checked=true};
    private readonly NumericUpDown publicHeaderReuse=new(){Minimum=1,Maximum=1000000,Value=15,Width=120,AccessibleName="公共头使用次数"};
    private readonly NumericUpDown proxyMaxUses=new(){Minimum=1,Maximum=1000000,Value=6,Width=120,AccessibleName="每入口账号数"};
    private readonly NumericUpDown deviceMaxUses=new(){Minimum=1,Maximum=int.MaxValue,Value=100,Width=120,AccessibleName="设备次数"};
    private readonly NumericUpDown deviceCooldownSeconds=new(){Minimum=0,Maximum=3600,Value=0,Width=120,AccessibleName="设备冷却 / 秒（0关闭）"};
    private readonly CheckBox skipAfterAccountSuccess = new() { Text = "成功账号自动跳过", AutoSize = true, Checked = false };
    private readonly Button fileDetails=new(){Text="导出业务详情TXT",AutoSize=true};
    private readonly TextBox resultEmail=new(){Width=230,PlaceholderText="完整邮箱精确查询（最多100条）",MaxLength=254};
    private readonly Button searchResultEmail=new(){Text="查询",AutoSize=true};
    private string resultQuery="";
    private readonly Button saveTaskConfiguration=new(){Text="保存任务配置（全局目录）",AutoSize=true};
    private bool fileStarting;
    private ProgressBar fileProcessBar => runProgress;
    private ProgressBar fileExportBar => runProgress;
    private Label fileExportInfo => stageCaption;
    private Button fileExport => exportResults;
    private Button fileExportCancel => cancelBatch;
    private Button filePrevious => previousPage;
    private Button fileNext => nextPage;
    private Label filePageInfo => pageCaption;
    private ComboBox fileCategory => resultFilter;
    private DataGridView fileGrid => grid;
    private string activeExportId = "";
    private bool fileExporting;
    private readonly Label dataFileInfo = new() { Text = "本地原位读取；网页上传缓存在 data/file-cache。", AutoSize = true, MaximumSize = new Size(285, 0), ForeColor = Color.SlateGray };
    private DataFileView? currentDataFile;
    private long dataPage = 1;
    private bool filePolling, registeringFile;
    private string fileRowsStamp = "";
    private string previewCacheTask="";
    private readonly Dictionary<string,DataFilePage> categoryPreviewCache=new();
    private void EnsurePreviewCacheTask(string id)
    {
        var key=baseUrl+"/"+id;if(previewCacheTask==key)return;
        previewCacheTask=key;categoryPreviewCache.Clear();
        foreach(var category in FileCategories)categoryPreviewCache[category]=new(){Preview=true};
    }
    private void ShowCachedCategory()
    {
        fileGrid.Rows.Clear();if(currentDataFile is null||resultQuery.Length!=0)return;
        EnsurePreviewCacheTask(currentDataFile.Id);
        var category=FileCategories[Math.Max(0,fileCategory.SelectedIndex)];
        if(categoryPreviewCache.TryGetValue(category,out var cached))ShowPreviewPage(cached);
    }
    private void ShowPreviewPage(DataFilePage page)
    {
        fileGrid.Rows.Clear();foreach(var row in page.Rows.Take(100))fileGrid.Rows.Add(FileCells(row));
        dataPage=1;filePageInfo.Text=$"{(page.LiveCache?"实时分类缓存":"预览")} {Math.Min(100,page.Rows.Count)}/100 条{(page.HasMore?"（还有更多）":"")} · 更多结果请输入完整邮箱查询 · {page.QueryMs:N1}ms";
        filePrevious.Enabled=fileNext.Enabled=false;
    }
    private string nativeSourcePath = "";
    private static readonly string[] FileCategories = ["all", "PasswordCorrect", "PasswordIncorrect", "NotActivated", "Locked", "TwoFactor", "NotExists", "Timeout", "Other"];

    private void AddFileInput(Action<Control, int> add)
    {
        FormClosed+=(_,_)=>metricCountTips.Dispose();
        add(new Label { Text = "数据文件", AutoSize = true, ForeColor = Color.SlateGray }, 20);
        add(openDataFile, 7); add(dataDropZone, 6); add(dataFileInfo, 5);
        add(new Label { Text = "从第几个开始（0=第1个）", AutoSize = true }, 10);add(startRow,5);add(new Label{Text="填100即从第100个账号开始。",AutoSize=true,MaximumSize=new Size(285,0),ForeColor=Color.SlateGray},3);
        add(new Label { Text = "并发数", AutoSize = true }, 14); add(mockConcurrency, 5);add(new Label{Text="每个任务线程自行注册设备并请求公共头；无额外并发限制。",AutoSize=true,MaximumSize=new Size(278,0)},5);
        add(new Label { Text = "账号请求重试（额外次数）", AutoSize = true }, 8);add(retryCount,5);
        add(new Label { Text = "每阶段超时 / 秒", AutoSize = true }, 8);add(timeoutSeconds,5);
        add(publicHeadersThroughProxy,10);add(new Label{Text="公共头使用次数",AutoSize=true},5);add(publicHeaderReuse,5);add(new Label{Text="每入口账号数",AutoSize=true},10);add(proxyMaxUses,5);add(new Label{Text="设备次数",AutoSize=true},10);add(deviceMaxUses,5);add(new Label{Text="设备冷却 / 秒（0关闭）",AutoSize=true},10);add(deviceCooldownSeconds,5);add(skipAfterAccountSuccess,10);add(debugMode,10);add(openDiagnostics,8);add(fileDetails,8);add(saveTaskConfiguration,8);
        saveTaskConfiguration.Click+=async(_,_)=>{try{await SaveSettingsAsync();}catch{}};
        filePrevious.Visible=fileNext.Visible=false;
        searchResultEmail.Click+=async(_,_)=>{var input=resultEmail.Text.Trim();if(!ValidPreviewEmail(input)){operationResult.Text="请输入完整邮箱，不支持模糊查询；留空可恢复预览。";return;}resultQuery=input;fileRowsStamp="";fileGrid.Rows.Clear();await PollDataFileAsync();};
        resultEmail.KeyDown+=(_,e)=>{if(e.KeyCode==Keys.Enter){e.SuppressKeyPress=true;searchResultEmail.PerformClick();}};
        fileDetails.Click+=async(_,_)=>await ExportDataFileAsync(true);
        openDiagnostics.Click+=(_,_)=>OpenTaskDiagnostics();
        openDataFile.Click += async (_, _) =>
        {
            using var picker = new OpenFileDialog { Filter = "TXT 数据文件|*.txt", Multiselect = false, Title = "选择本地数据文件（原位只读）" };
            if (picker.ShowDialog(this) == DialogResult.OK) await RegisterLocalDataFileAsync(picker.FileName);
        };
    }
    private async Task StartDataSimulationAsync()
    {
        if (viewingHistory || clearingData || fileInputFailed || fileStarting || registeringFile || fileExporting || currentDataFile is null || currentDataFile.State == "Running" || string.IsNullOrEmpty(baseUrl)) return;
        fileStarting = true; UpdateButtons();
        try
        {
            if(currentDataFile.ValidationStarted)
            {
                currentDataFile=await ApiAsync<DataFileView>("/files/"+currentDataFile.Id+"/repeat",HttpMethod.Post);
                if(currentDataFile is null)return;
                fileCategory.SelectedIndex=0;dataPage=1;fileRowsStamp="";fileGrid.Rows.Clear();
            }
            if (string.IsNullOrWhiteSpace(sourceUrl.Text)) { operationResult.Text = "请填写代理API；SOCKS5默认启用。"; return; }
            await SaveSettingsAsync(false);
            operationResult.Text = "正在提取首批IP；返回后立即共享给全部并发，不等待等量IP…";
            var requestedConcurrency=(int)mockConcurrency.Value;
            currentDataFile = await ApiAsync<DataFileView>("/files/" + currentDataFile.Id + "/simulate", HttpMethod.Post,
                new FileSimulationRequest { KeepPreparingDevices=true,StartRow=(long)startRow.Value,PublicHeadersThroughProxy=publicHeadersThroughProxy.Checked,PublicHeaderReuse=(int)publicHeaderReuse.Value,ProxyMaxUses=(int)proxyMaxUses.Value,Concurrency = requestedConcurrency, UseProxyFlow = true, ValidateRowFormat=false,SkipAfterAccountSuccess=skipAfterAccountSuccess.Checked,UseDevicePool=true,DeviceMaxUses=(int)deviceMaxUses.Value,DeviceCooldownSeconds=(int)deviceCooldownSeconds.Value,DebugMode=debugMode.Checked,ProxyTtlSeconds=60 });
            if(currentDataFile is not null)operationResult.Text=FilePhaseText(currentDataFile)+(currentDataFile.Concurrency<requestedConcurrency?$" · 已按账号数将并发 {requestedConcurrency} 降为 {currentDataFile.Concurrency}":"");
            dataPage = 1; fileRowsStamp = ""; await PollDataFileAsync();
        }
        catch { operationResult.Text = "未开始：请检查代理API、白名单、文件状态和当前任务。"; }
        finally { fileStarting = false; UpdateButtons(); }
    }
    private async Task RegisterLocalDataFileAsync(string path)
    {
        if(!FileInputAvailable){FileInputError("服务未就绪或任务正在运行，请稍后选择文件。");return;}
        registeringFile = true;fileSelectionEpoch++;fileInputFailed=false;viewingHistory=false;historyContext.Text="当前任务 · "+Path.GetFileName(path); UpdateButtons(); openDataFile.Enabled = false;dataFileInfo.ForeColor=Color.SlateGray; dataFileInfo.Text = $"正在打开：{Path.GetFileName(path)}";
        try { currentDataFile = await ApiAsync<DataFileView>("/files/local", HttpMethod.Post, new LocalDataFileRequest { Path = path, PrepareOnly = true });ResetTaskDefaults(); nativeSourcePath = Path.GetFullPath(path);if(currentDataFile is not null)dataFileInfo.Text=DescribeInput(currentDataFile); SetResultsView(true); dataPage = 1; fileRowsStamp = ""; await PollDataFileAsync(); }
        catch(HttpRequestException error){FileInputError(error.Message);}
        catch { FileInputError("未就绪：请检查文件可读、UTF-8账号----密码格式，以及当前是否有任务运行。"); }
        finally { registeringFile = false; openDataFile.Enabled = true; UpdateButtons(); }
    }
    private static bool ValidPreviewEmail(string value)=>value.Length<=254&&(value.Length==0||System.Text.RegularExpressions.Regex.IsMatch(value,@"^[^@\s]+@[^@\s]+$",System.Text.RegularExpressions.RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1)));
    private void ResetTaskDefaults()
    {
        // Global task parameters are intentionally retained when selecting a new file.
        resultQuery="";resultEmail.Text="";
    }
    private async Task PollDataFileAsync()
    {
        if (clearingData || filePolling || string.IsNullOrEmpty(baseUrl) || IsDisposed || Disposing) return;
        filePolling = true; var expected = baseUrl;var inputEpoch=fileSelectionEpoch;
        try
        {
            var view = await ApiAsync<DataFileView>("/files/current"); if (view is null || expected != baseUrl || inputEpoch!=fileSelectionEpoch || IsDisposed || Disposing) return;
            if(view.UseDevicePool&&view.State=="Running"){deviceMaxUses.Value=Math.Clamp(view.DeviceMaxUses,1,int.MaxValue);deviceCooldownSeconds.Value=Math.Clamp(view.DeviceCooldownMs/1000,0,3600);proxyMaxUses.Value=Math.Clamp(view.ProxyMaxUses,1,1000000);}
            var changed = currentDataFile?.Id != view.Id; currentDataFile = view;EnsurePreviewCacheTask(view.Id);
            if (changed) { dataPage = 1; fileRowsStamp = ""; SetResultsView(true); }
            if (!dataResultsView) return;
            var percent = view.TotalBytes > 0 ? view.BytesRead * 100d / view.TotalBytes : view.State == "Completed" ? 100 : 0;
            if(!registeringFile&&!fileInputFailed){dataFileInfo.ForeColor=Color.SlateGray;dataFileInfo.Text=DescribeInput(view);}
            ApplyFileSummary(view);
            if(!fileStarting&&!fileExporting)operationResult.Text=view.State=="Running"&&view.ValidationStarted
                ?"验证中；瞬时代理/公共头异常由当前 Worker 自动重试，不会终止任务。"
                :FilePhaseText(view);
            fileSimulate.Enabled = !viewingHistory && !clearingData && !fileInputFailed && !registeringFile && !fileStarting && !fileExporting && view.State != "Running";
            cancelBatch.Enabled = activeExportId.Length > 0 || (!fileExporting && view.State == "Running"); fileExport.Enabled = !fileInputFailed && !fileExporting && view.State != "Running" && view.RowsCommitted > 0;
            var category = FileCategories[Math.Max(0, fileCategory.SelectedIndex)]; var stamp = $"{view.Id}/{view.State}/{view.RowsCommitted}/{view.RowsFinished}/{dataPage}/{category}/{resultQuery}";
            if (stamp != fileRowsStamp)
            {
                var requestedPage = dataPage;var askedQuery=resultQuery;
                var page = await ApiAsync<DataFilePage>($"/files/{view.Id}/rows?page=1&size=100&category={category}&preview=true&query={Uri.EscapeDataString(askedQuery)}");
                if (page is null || expected != baseUrl || inputEpoch!=fileSelectionEpoch || requestedPage != dataPage || askedQuery!=resultQuery || category!=FileCategories[Math.Max(0,fileCategory.SelectedIndex)] || !dataResultsView || IsDisposed || Disposing) return;
                page=page with{Rows=page.Rows.Take(100).ToList()};
                if(askedQuery.Length==0)categoryPreviewCache[category]=page;
                fileGrid.Rows.Clear();
                foreach (var row in page.Rows.Take(100)) fileGrid.Rows.Add(FileCells(row));
                var pages = Math.Max(1, (page.Total + 99) / 100);
                if(page.Preview){dataPage=1;filePageInfo.Text=$"{(page.LiveCache?"实时分类缓存":"预览")} {Math.Min(100,page.Rows.Count)}/100 条{(page.HasMore?"（还有更多）":"")} · 更多结果请输入完整邮箱查询 · {page.QueryMs:N1}ms";filePrevious.Enabled=fileNext.Enabled=false;}
                else if(page.LiveCache){dataPage=1;filePageInfo.Text=$"实时缓存 {page.Total:N0}/{page.LiveCapacity:N0} 条 · 累计返回 {page.ReturnedTotal:N0} · 查询 {page.QueryMs:N1}ms";filePrevious.Enabled=fileNext.Enabled=false;}
                else{filePageInfo.Text = $"第 {dataPage:N0}/{pages:N0} 页 · {page.Total:N0} 行 · 查询 {page.QueryMs:N1}ms"; filePrevious.Enabled = dataPage > 1; fileNext.Enabled = dataPage < pages;}
                fileRowsStamp = stamp;
            }
        }
        catch { /* File cache failures do not disturb the independent proxy task/UI. */ }
        finally { filePolling = false; UpdateButtons(); }
    }
    private static string ShortDeviceId(string value)=>string.IsNullOrEmpty(value)?"—":value.Length<=18?value:value[..8]+"…"+value[^6..];
    private static object[] FileCells(DataFileRow row)=>[row.LineNumber,row.Account+(row.Truncated&&row.Password.Length==0?"…":""),row.Password+(row.Truncated&&row.Password.Length>0?"…":""),FileStatus(row.Status),row.VerificationElapsedMs>0?$"{row.VerificationElapsedMs:N0} ms":"—",row.SrpComputeMicroseconds>0?$"{row.SrpComputeMicroseconds/1000d:N3} ms":"—",row.TimeoutCount,ShortDeviceId(row.DeviceId),string.IsNullOrEmpty(row.DeviceModel)?"—":row.DeviceModel,string.IsNullOrEmpty(row.DeviceOsVersion)?"—":row.DeviceOsVersion,row.DeviceMaxUses>0?$"{row.DeviceUsed}/{row.DeviceMaxUses}":"—",row.HttpStatus?.ToString()??"—",string.IsNullOrEmpty(row.BusinessCode)?"—":row.BusinessCode,row.Stage is 0?"init":row.Stage is 1?"complete":"—",DisplayText(string.IsNullOrEmpty(row.Reason)?row.Detail:row.Reason),DisplayText(row.TimeoutDetail)];
    private static string FileStatus(string state) => state switch { "Skipped" => "已跳过", "PasswordCorrect" => "密码正确", "PasswordIncorrect" => "密码错误", "NotActivated" => "未激活", "Locked" => "锁定", "TwoFactor" => "双重验证", "NotExists" => "不存在", "Timeout" => "超时", "Other" => "其他", "Parsed" => "已解析（未业务校验）", "Empty" => "空行", "InvalidUtf8" => "编码错误", "TooLong" => "行过长", _ => state };
    private async Task ExportDataFileAsync(bool details=false)
    {
        if (currentDataFile is null) return;
        if(details&&(currentDataFile.State=="Running"||currentDataFile.SqliteResultsVersion==0))return;
        var category = FileCategories[Math.Max(0, fileCategory.SelectedIndex)];
        var activeCategories=FileCategories.Skip(1).Where(item=>currentDataFile.Counts.GetValueOrDefault(item)>0).ToArray();
        var bundle=!details&&category=="all"&&activeCategories.Length>1;
        var categoryName=category=="all"&&activeCategories.Length==1?FileStatus(activeCategories[0]):category=="all"?"全部结果":FileStatus(category);
        var exportTime=DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd_HH-mm-ss",System.Globalization.CultureInfo.InvariantCulture);
        var extension=bundle?"zip":"txt";
        var exportRows=category=="all"?activeCategories.Sum(item=>currentDataFile.Counts.GetValueOrDefault(item)):currentDataFile.Counts.GetValueOrDefault(category);
        using var picker = new SaveFileDialog { FileName = $"{exportTime}_{categoryName}({exportRows.ToString(System.Globalization.CultureInfo.InvariantCulture)})_{(details?"业务详情":"账号密码")}.{extension}",DefaultExt=extension,AddExtension=true, Filter = bundle?"ZIP 压缩包|*.zip":"TXT 文件|*.txt", Title = category=="all"?"导出全部结果（单分类TXT，多分类ZIP）":"按当前分类流式导出（非仅当前页）" };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        if (string.Equals(Path.GetFullPath(picker.FileName), nativeSourcePath, StringComparison.OrdinalIgnoreCase)) { dataFileInfo.Text = "不能导出覆盖源文件，请选择其他目标。"; return; }
        fileExporting = true; resultsView.Enabled = false; fileExport.Enabled = false; var clock = Stopwatch.StartNew();
        try
        {
            var format=details?"details":category=="all"?"accountPasswordBundle":"accountPassword";
            var export = await ApiAsync<FileExportView>($"/files/{currentDataFile.Id}/exports?category={category}&format={format}", HttpMethod.Post);
            if (export is null) return; activeExportId = export.Id; fileExportCancel.Enabled = true;
            while (export.State == "Running")
            {
                fileExportBar.Value = (int)Math.Clamp(export.Percent * 10, 0, 1000);
                fileExportInfo.Text = $"导出生成 {export.Percent:N1}% · {export.RowsWritten:N0}/{export.TotalRows:N0} 行 · {export.BytesWritten / 1048576d:N1} MiB · {export.MiBPerSecond:N1} MiB/s";
                await Task.Delay(500); export = await ApiAsync<FileExportView>("/file-exports/" + activeExportId) ?? throw new IOException();
            }
            if (export.State != "Completed") { fileExportInfo.Text = "导出 " + export.State + "：" + DisplayText(export.Error); return; }
            activeExportId = ""; fileExportCancel.Enabled = false;
            var ticket = await ApiAsync<JsonElement>("/file-exports/" + export.Id + "/download-ticket", HttpMethod.Post);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = Timeout.InfiniteTimeSpan };
            using var response = await client.GetAsync(baseUrl + ticket.GetProperty("url").GetString(), HttpCompletionOption.ResponseHeadersRead); response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(); await using var output = new FileStream(picker.FileName, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
            var buffer = new byte[65536]; var last = 0L; int n;
            while ((n = await stream.ReadAsync(buffer)) > 0) { await output.WriteAsync(buffer.AsMemory(0,n)); if (clock.ElapsedMilliseconds - last < 500) continue; last = clock.ElapsedMilliseconds; fileExportBar.Value = export.BytesWritten > 0 ? (int)Math.Clamp(output.Length * 1000d / export.BytesWritten,0,1000) : 1000; fileExportInfo.Text = $"下载 {output.Length / 1048576d:N1}/{export.BytesWritten / 1048576d:N1} MiB"; }
            fileExportBar.Value = 1000; fileExportInfo.Text = $"导出完成 {output.Length / 1048576d:N1} MiB · {clock.Elapsed.TotalSeconds:N1}s · SHA256 {export.Sha256[..12]}…";
        }
        catch { dataFileInfo.Text = "导出未完成，请检查源文件是否变化、服务器状态及写入权限。"; }
        finally { fileExporting = false; resultsView.Enabled = true; fileExport.Enabled = true; fileExportCancel.Enabled = false; activeExportId = ""; }
    }
}

