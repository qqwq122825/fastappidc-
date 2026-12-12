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
    private readonly ProgressBar fileOpenProgress=new(){Minimum=0,Maximum=1000,Value=0,Height=12,Visible=false,Style=ProgressBarStyle.Continuous};
    private Button fileSimulate => testButton;
    private readonly CheckBox mockProxyFlow = new() { Text = "连接代理（SOCKS5）", AutoSize = true, Checked = true };
    private readonly Label proxyPoolInfo = new() { Text = "IP池状态：未启动（首次补满，之后可用入口低于目标一半才补池）。", AutoSize = true, MaximumSize = new Size(285,0), ForeColor=Color.SlateGray };
    private readonly NumericUpDown mockConcurrency = new() { Minimum = 1, Maximum = 8192, Value = 2000, Width = 120, AccessibleName = "并发数" };
    private readonly NumericUpDown startRow=new(){Minimum=0,Maximum=int.MaxValue,Value=0,Width=120,AccessibleName="从第几个开始（0=第1个）"};
    private readonly CheckBox lowIpMode=new(){Text="低IP模式（默认开启）",AutoSize=true,Checked=true};
    private readonly NumericUpDown lowIpPoolTarget=new(){Minimum=1,Maximum=8192,Value=FileSimulationRequest.DefaultLowIpPoolTarget,Width=90,AccessibleName="低IP模式IP池目标（默认200）"};
    private readonly TextBox gatewayEndpoint=new(){Width=278,PlaceholderText="轮换网关 host:端口:账号:密码（填到 region-any 即可；带 session 的整串也能粘贴）",MaxLength=512,AccessibleName="轮换网关"};
    private readonly CheckBox publicHeadersThroughProxy=new(){Text="全局代理（勾选=注册/公共头/验证都走代理；默认直连）",AutoSize=true,Checked=false};
    private readonly NumericUpDown publicHeaderReuse=new(){Minimum=1,Maximum=1000000,Value=15,Width=120,AccessibleName="公共头使用次数"};
    private readonly NumericUpDown deviceMaxUses=new(){Minimum=1,Maximum=int.MaxValue,Value=100,Width=120,AccessibleName="设备次数"};
    private readonly NumericUpDown deviceCooldownSeconds=new(){Minimum=0,Maximum=3600,Value=0,Width=120,AccessibleName="设备冷却 / 秒（0关闭）"};
    private readonly CheckBox skipAfterAccountSuccess = new() { Text = "成功账号自动跳过", AutoSize = true, Checked = false };
    private readonly Button fileDetails=new(){Text="导出业务详情TXT",AutoSize=true};
    private readonly TextBox resultEmail=new(){Width=230,PlaceholderText="完整邮箱精确查询（最多100条）",MaxLength=254};
    private readonly Button searchResultEmail=new(){Text="查询",AutoSize=true};
    private string resultQuery="";
    private readonly Button saveTaskConfiguration=new(){Text="保存任务配置（全局目录）",AutoSize=true};
    private bool fileStarting;
    private CancellationTokenSource? fileStartCancellation;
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
    private bool filePolling, fileRowsPolling, registeringFile;
    private string fileRowsStamp = "";
    private string previewCacheTask="";
    private readonly Dictionary<string,DataFilePage> categoryPreviewCache=new();
    private void EnsurePreviewCacheTask(string id)
    {
        var key=baseUrl+"/"+id;if(previewCacheTask==key)return;
        previewCacheTask=key;categoryPreviewCache.Clear();fileGrid.Rows.Clear();
        foreach(var category in FileCategories)categoryPreviewCache[category]=new(){Preview=true};
    }
    private void ShowCachedCategory()
    {
        if(currentDataFile is null||resultQuery.Length!=0){fileGrid.Rows.Clear();return;}
        EnsurePreviewCacheTask(currentDataFile.Id);
        var category=FileCategories[Math.Max(0,fileCategory.SelectedIndex)];
        if(categoryPreviewCache.TryGetValue(category,out var cached))ShowPreviewPage(cached);else fileGrid.Rows.Clear();
    }
    private void ShowPreviewPage(DataFilePage page)
    {
        RenderFileRows(page);
        dataPage=1;filePageInfo.Text=$"{(page.LiveCache?"实时分类缓存":page.Query.Length>0?"查询结果":"最近已提交")} {Math.Min(100,page.Rows.Count)}/100 条{(page.HasMore?"（还有更多）":"")} · 更多结果请输入完整邮箱查询 · {page.QueryMs:N1}ms";
        filePrevious.Enabled=fileNext.Enabled=false;
    }
    private void RenderFileRows(DataFilePage page)
    {
        var cells=page.Rows.TakeLast(100).Select(FileCells).ToArray();
        if(fileGrid.Rows.Count==cells.Length && cells.Select((row,i)=>row.Select((cell,j)=>Equals(fileGrid.Rows[i].Cells[j].Value,cell)).All(same=>same)).All(same=>same))return;
        fileGrid.SuspendLayout();
        // 只在行数变化时重建；否则按单元格改动，避免每秒 Clear/Add 触发整表布局与重绘。
        if(fileGrid.Rows.Count!=cells.Length)
        {
            fileGrid.Rows.Clear();foreach(var row in cells)fileGrid.Rows.Add(row);
        }
        else
        {
            for(var i=0;i<cells.Length;i++)
                for(var j=0;j<cells[i].Length&&j<fileGrid.Columns.Count;j++)
                    if(!Equals(fileGrid.Rows[i].Cells[j].Value,cells[i][j]))fileGrid.Rows[i].Cells[j].Value=cells[i][j];
        }
        fileGrid.ResumeLayout();
    }
    private string nativeSourcePath = "";
    private static readonly string[] FileCategories = ["all", "PasswordCorrect", "PasswordIncorrect", "NotActivated", "Locked", "TwoFactor", "NotExists", "Timeout", "Other"];

    private void AddFileInput(Action<Control, int> add)
    {
        FormClosed+=(_,_)=>metricCountTips.Dispose();
        add(new Label { Text = "数据文件", AutoSize = true, ForeColor = Color.SlateGray }, 20);
        add(openDataFile, 7); add(dataDropZone, 6); add(dataFileInfo, 5);add(fileOpenProgress,4);
        add(new Label { Text = "从第几个开始（0=第1个）", AutoSize = true }, 10);add(startRow,5);add(new Label{Text="填100即从第100个账号开始。",AutoSize=true,MaximumSize=new Size(285,0),ForeColor=Color.SlateGray},3);
        add(new Label { Text = "并发数", AutoSize = true }, 14); add(mockConcurrency, 5);add(lowIpMode,8);
        add(new Label { Text = "IP池目标", AutoSize = true }, 8); add(lowIpPoolTarget, 5);
        add(new Label { Text = "轮换网关（留空=用代理 API 的 IP 列表）", AutoSize = true, MaximumSize = new Size(278, 0) }, 6); add(gatewayEndpoint, 4);
        poolTargetHint=new Label{Text=PoolTargetHintText(),AutoSize=true,MaximumSize=new Size(278,0)};
        add(new Label{Text="入口握手失败直接摘除；设备注册/公共头连续失败3次才摘除，活跃线程不受影响；业务503只换IP不删除。",AutoSize=true,MaximumSize=new Size(278,0)},5);add(poolTargetHint,3);add(proxyPoolInfo,5);
        add(new Label { Text = "账号请求重试（额外次数）", AutoSize = true }, 8);add(retryCount,5);
        add(new Label { Text = "每阶段超时 / 秒", AutoSize = true }, 8);add(timeoutSeconds,5);
        add(publicHeadersThroughProxy,10);add(new Label{Text="公共头使用次数",AutoSize=true},5);add(publicHeaderReuse,5);
        add(new Label{Text="设备次数",AutoSize=true},10);add(deviceMaxUses,5);add(new Label{Text="设备冷却 / 秒（0关闭）",AutoSize=true},10);add(deviceCooldownSeconds,5);add(skipAfterAccountSuccess,10);add(debugMode,10);add(fileDetails,8);add(saveTaskConfiguration,8);
        saveTaskConfiguration.Click+=async(_,_)=>{try{await SaveSettingsAsync();}catch{}};
        filePrevious.Visible=fileNext.Visible=false;
        searchResultEmail.Click+=async(_,_)=>{var input=resultEmail.Text.Trim();if(!ValidPreviewEmail(input)){operationResult.Text="请输入完整邮箱，不支持模糊查询；留空可恢复预览。";return;}resultQuery=input;fileRowsStamp="";fileGrid.Rows.Clear();await PollDataFileAsync();};
        resultEmail.KeyDown+=(_,e)=>{if(e.KeyCode==Keys.Enter){e.SuppressKeyPress=true;searchResultEmail.PerformClick();}};
        fileDetails.Click+=async(_,_)=>await ExportDataFileAsync(true);
        openDataFile.Click += async (_, _) =>
        {
            using var picker = new OpenFileDialog { Filter = "TXT 数据文件|*.txt", Multiselect = false, Title = "选择本地数据文件（原位只读）" };
            if (picker.ShowDialog(this) == DialogResult.OK) await RegisterLocalDataFileAsync(picker.FileName);
        };
    }
    private async Task StartDataSimulationAsync()
    {
        using var startup = RunLog.BeginStartup();
        if (viewingHistory || clearingData || fileInputFailed || fileStarting || registeringFile || fileExporting || currentDataFile is null || currentDataFile.State == "Running" || string.IsNullOrEmpty(baseUrl)) { startup.Blocked("precondition"); return; }
        using var startStop=new CancellationTokenSource();fileStartCancellation=startStop;
        fileStarting = true;RunLog.Info("task","start-click",$"fileId={currentDataFile.Id} startRow={(long)startRow.Value} concurrency={(int)mockConcurrency.Value}");UpdateButtons();
        try
        {
            if(currentDataFile.ValidationStarted)
            {
                // 引擎明确拒绝"已启动任务重新校验"（历史任务只读）。要再跑一遍必须重新登记同一份 TXT。
                if(viewingHistory||string.IsNullOrWhiteSpace(nativeSourcePath)||!File.Exists(nativeSourcePath))
                {
                    startup.Blocked("source-unavailable");
                    operationResult.Text="该文件已跑完或正在查看历史结果：请重新选择 TXT 后再开始。";
                    return;
                }
                startup.Step("reregister-input");
                var reopened=await ApiAsync<LocalFileOpenView>("/local-file-open",HttpMethod.Post,new{path=nativeSourcePath});
                if(reopened?.Result is not DataFileView fresh){startup.Blocked("source-registration-empty");operationResult.Text="无法重新登记该 TXT；请重新选择文件后再开始。";return;}
                currentDataFile=fresh;fileCategory.SelectedIndex=0;dataPage=1;fileRowsStamp="";fileGrid.Rows.Clear();
            }
            if (string.IsNullOrWhiteSpace(sourceUrl.Text)) { startup.Blocked("settings-missing"); operationResult.Text = "请填写代理API；SOCKS5默认启用。"; return; }
            startup.Step("save-settings");
            await SaveSettingsAsync(false);
            var requestedConcurrency=(int)mockConcurrency.Value;
            var requestedPoolTarget=PoolTargetValue();
            operationResult.Text = lowIpMode.Checked?$"正在提取目标{requestedPoolTarget:N0}个IP；准备连续失败3次才摘除，业务503仅换IP…":$"正在提取目标{requestedConcurrency:N0}个IP；准备连续失败3次才摘除，业务503仅换IP…";
            startup.Step("submit-start");
            currentDataFile = await ApiAsync<DataFileView>("/files/" + currentDataFile.Id + "/simulate", HttpMethod.Post,
                new FileSimulationRequest { MaxBufferedRows=FileSimulationRequest.DefaultMaxBufferedRows,KeepPreparingDevices=true,StartRow=(long)startRow.Value,PublicHeadersThroughProxy=publicHeadersThroughProxy.Checked,PublicHeaderReuse=(int)publicHeaderReuse.Value,ProxyMaxUses=0,LowIpMode=lowIpMode.Checked,LowIpPoolTarget=requestedPoolTarget,Concurrency = requestedConcurrency, UseProxyFlow = true, ValidateRowFormat=false,SkipAfterAccountSuccess=skipAfterAccountSuccess.Checked,UseDevicePool=true,DeviceMaxUses=(int)deviceMaxUses.Value,DeviceCooldownSeconds=(int)deviceCooldownSeconds.Value,DebugMode=debugMode.Checked,ProxyTtlSeconds=60 },startStop.Token);
            if(currentDataFile is not null){startup.AttachTask(currentDataFile.Id);operationResult.Text=FilePhaseText(currentDataFile)+(currentDataFile.Concurrency<requestedConcurrency?$" · 已按账号数将并发 {requestedConcurrency} 降为 {currentDataFile.Concurrency}":"");RunLog.Info("task","started",$"taskId={currentDataFile.Id} concurrency={currentDataFile.Concurrency}");}
            startup.Step("refresh-status");
            dataPage = 1; fileRowsStamp = ""; await PollDataFileAsync();
            startup.Complete();
        }
        catch(OperationCanceledException)when(startStop.IsCancellationRequested){startup.Cancelled();operationResult.Text="已取消启动请求；请确认当前任务状态。";}
        catch(Exception error){startup.Failed(error);RunLog.Error("task","start-failed",error);operationResult.Text = "未开始：请检查代理API、白名单、文件状态和当前任务。"; }
        finally { if(ReferenceEquals(fileStartCancellation,startStop))fileStartCancellation=null;fileStarting = false; UpdateButtons(); }
    }
    private async Task RegisterLocalDataFileAsync(string path)
    {
        if(!FileInputAvailable){FileInputError("服务未就绪或任务正在运行，请稍后选择文件。");return;}
        registeringFile = true;fileSelectionEpoch++;fileInputFailed=false;viewingHistory=false;historyContext.Text="当前任务 · "+Path.GetFileName(path);RunLog.Info("file","open",$"name={Path.GetFileName(path)} bytes={(File.Exists(path)?new FileInfo(path).Length:0)}");UpdateButtons(); openDataFile.Enabled = false;dataFileInfo.ForeColor=Color.SlateGray; dataFileInfo.Text = $"正在识别编码：{Path.GetFileName(path)}";fileOpenProgress.Visible=true;fileOpenProgress.Style=ProgressBarStyle.Marquee;fileOpenProgress.MarqueeAnimationSpeed=25;
        try
        {
            var opening=await ApiAsync<LocalFileOpenView>("/local-file-open",HttpMethod.Post,new LocalDataFileRequest{Path=path,PrepareOnly=true})??throw new IOException("后台未返回文件打开任务。");
            while(opening.State is "Detecting" or "Converting")
            {
                ShowLocalOpenProgress(opening);await Task.Delay(150);opening=await ApiAsync<LocalFileOpenView>("/local-file-open/"+opening.Ticket)??throw new IOException("文件打开任务已丢失。");
            }
            ShowLocalOpenProgress(opening);if(opening.State!="Completed"||opening.Result is null)throw new IOException(opening.Message.Length>0?opening.Message:"文件未能完成识别或转码。");
            currentDataFile=opening.Result;ResetTaskDefaults();nativeSourcePath=Path.GetFullPath(path);dataFileInfo.Text=DescribeInput(currentDataFile);SetResultsView(true);dataPage=1;fileRowsStamp="";await PollDataFileAsync();
        }
        catch(HttpRequestException error){RunLog.Error("file","open-failed",error);FileInputError(error.Message);}
        catch(IOException error){RunLog.Error("file","open-failed",error);FileInputError(error.Message);}
        catch(Exception error){RunLog.Error("file","open-failed",error);FileInputError("未就绪：请检查文件可读、UTF-8账号----密码格式，以及当前是否有任务运行。");}
        finally { registeringFile = false; openDataFile.Enabled = true; UpdateButtons(); }
    }
    private void ShowLocalOpenProgress(LocalFileOpenView opening)
    {
        if(IsDisposed||Disposing)return;fileOpenProgress.Visible=true;
        if(opening.State=="Detecting"){fileOpenProgress.Style=ProgressBarStyle.Marquee;fileOpenProgress.MarqueeAnimationSpeed=25;dataFileInfo.Text=$"正在识别编码：{opening.Name}";return;}
        fileOpenProgress.Style=ProgressBarStyle.Continuous;fileOpenProgress.MarqueeAnimationSpeed=0;var ratio=opening.TotalBytes>0?Math.Clamp(opening.BytesProcessed/(double)opening.TotalBytes,0,1):0;fileOpenProgress.Value=(int)Math.Round(ratio*fileOpenProgress.Maximum);
        dataFileInfo.Text=opening.State switch{"Converting"=>$"转码中：{opening.Encoding} → UTF-8 · {ratio:P1} · {InputSize(opening.BytesProcessed)}/{InputSize(opening.TotalBytes)}","Completed"=>opening.Message,"Failed" or "Cancelled"=>opening.Message,_=>opening.Message};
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
            if(view.UseDevicePool&&view.State=="Running"){deviceMaxUses.Value=Math.Clamp(view.DeviceMaxUses,1,int.MaxValue);deviceCooldownSeconds.Value=Math.Clamp(view.DeviceCooldownMs/1000,0,3600);}
            var changed = currentDataFile?.Id != view.Id; currentDataFile = view;EnsurePreviewCacheTask(view.Id);
            if (changed) { dataPage = 1; fileRowsStamp = ""; SetResultsView(true); }
            if (!dataResultsView) return;
            if(!registeringFile&&!fileInputFailed){dataFileInfo.ForeColor=Color.SlateGray;dataFileInfo.Text=DescribeInput(view);}
            ApplyFileSummary(view);
            if(!fileStarting&&!fileExporting)operationResult.Text=view.State=="Running"&&view.ValidationStarted&&!view.Paused&&!view.Stopping
                ?"验证中；瞬时代理/公共头异常由当前 Worker 自动重试，不会终止任务。"
                :FilePhaseText(view);
            fileSimulate.Enabled = !viewingHistory && !clearingData && !fileInputFailed && !registeringFile && !fileStarting && !fileExporting && view.State != "Running";
            cancelBatch.Enabled = activeExportId.Length > 0 || fileStarting || (!fileExporting && view.State == "Running"); fileExport.Enabled = !fileInputFailed && !fileExporting && view.State != "Running" && view.RowsCommitted > 0;
            // Fire separately: a 30-second row query must not hold the status gate.
            _ = PollFileRowsAsync(view, expected, inputEpoch);
        }
        catch { /* Keep the last successful status on transient read failure. */ }
        finally { filePolling = false; UpdateButtons(); }
    }
    private async Task PollFileRowsAsync(DataFileView view, string expected, long inputEpoch)
    {
        if(fileRowsPolling || !Visible || WindowState==FormWindowState.Minimized)return;
        fileRowsPolling=true;
        try
        {
            var category = FileCategories[Math.Max(0, fileCategory.SelectedIndex)]; // RowsFinished 必须进标记：提交头被慢行卡住时 RowsCommitted 不动，而实时队列仍在增长。
            var stamp = $"{view.Id}/{view.State}/{view.RowsCommitted}/{view.RowsFinished}/{view.DeferredRetriesCompleted}/{view.PreviewContentVersion}/{dataPage}/{category}/{resultQuery}";
            if (stamp != fileRowsStamp)
            {
                var requestedPage = dataPage;var askedQuery=resultQuery;
                var page = await ApiAsync<DataFilePage>($"/files/{view.Id}/rows?page=1&size=100&category={category}&preview=true&query={Uri.EscapeDataString(askedQuery)}");
                if (page is null || expected != baseUrl || inputEpoch!=fileSelectionEpoch || currentDataFile?.Id!=view.Id || requestedPage != dataPage || askedQuery!=resultQuery || category!=FileCategories[Math.Max(0,fileCategory.SelectedIndex)] || !dataResultsView || IsDisposed || Disposing) return;
                page=page with{Rows=page.Rows.TakeLast(100).ToList()};
                if(askedQuery.Length==0)categoryPreviewCache[category]=page;
                RenderFileRows(page);
                if(page.Preview){dataPage=1;filePageInfo.Text=$"{(page.LiveCache?"实时分类缓存":page.Query.Length>0?"查询结果":"最近已提交")} {Math.Min(100,page.Rows.Count)}/100 条{(page.HasMore?"（还有更多）":"")} · 更多结果请输入完整邮箱查询 · {page.QueryMs:N1}ms";filePrevious.Enabled=fileNext.Enabled=false;}
                else if(page.LiveCache){dataPage=1;filePageInfo.Text=$"实时缓存 {page.Total:N0}/{page.LiveCapacity:N0} 条 · 累计返回 {page.ReturnedTotal:N0} · 查询 {page.QueryMs:N1}ms";filePrevious.Enabled=fileNext.Enabled=false;}
                else{dataPage=1;filePageInfo.Text = $"分类预览 {Math.Min(100,page.Rows.Count)}/100 条 · 总计 {page.Total:N0} 行 · {page.QueryMs:N1}ms"; filePrevious.Enabled = fileNext.Enabled = false;}
                fileRowsStamp = stamp;
            }
        }
        catch { /* The next status tick retries rows; status never waits on this gate. */ }
        finally { fileRowsPolling=false; }
    }
    private static string ShortDeviceId(string value)=>string.IsNullOrEmpty(value)?"—":value.Length<=18?value:value[..8]+"…"+value[^6..];
    private static object[] FileCells(DataFileRow row)=>[row.LineNumber,row.Account+(row.Truncated&&row.Password.Length==0?"…":""),row.Password+(row.Truncated&&row.Password.Length>0?"…":""),FileStatus(row.Status),row.VerificationElapsedMs>0?$"{row.VerificationElapsedMs:N0} ms":"—",row.SrpComputeMicroseconds>0?$"{row.SrpComputeMicroseconds/1000d:N3} ms":"—",row.TimeoutCount,ShortDeviceId(row.DeviceId),string.IsNullOrEmpty(row.DeviceModel)?"—":row.DeviceModel,string.IsNullOrEmpty(row.DeviceOsVersion)?"—":row.DeviceOsVersion,row.DeviceMaxUses>0?$"{row.DeviceUsed}/{row.DeviceMaxUses}":"—",row.HttpStatus?.ToString()??"—",string.IsNullOrEmpty(row.BusinessCode)?"—":row.BusinessCode,row.Stage is 0?"init":row.Stage is 1?"complete":"—",DisplayText(string.IsNullOrEmpty(row.Reason)?row.Detail:row.Reason),DisplayText(row.AppleRawReason),DisplayText(row.TimeoutDetail)];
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
        RunLog.Info("export","click",$"taskId={currentDataFile.Id} category={category} format={(details?"details":bundle?"bundle":"accountPassword")} rows={exportRows}");
        using var picker = new SaveFileDialog { FileName = $"{exportTime}_{categoryName}({exportRows.ToString(System.Globalization.CultureInfo.InvariantCulture)})_{(details?"业务详情":"账号密码")}.{extension}",DefaultExt=extension,AddExtension=true, Filter = bundle?"ZIP 压缩包|*.zip":"TXT 文件|*.txt", Title = category=="all"?"导出全部结果（单分类TXT，多分类ZIP）":"按当前分类流式导出（非仅当前页）" };
        DialogResult choice;try{choice=picker.ShowDialog(this);}catch(Exception error){RunLog.Error("export","save-dialog-failed",error);dataFileInfo.Text="无法打开保存窗口，请把 data\\run.log 发给开发者。";return;}
        if (choice != DialogResult.OK){RunLog.Info("export","save-dialog-cancelled");return;}
        RunLog.Info("export","target-selected",$"name={Path.GetFileName(picker.FileName)}");
        if (string.Equals(Path.GetFullPath(picker.FileName), nativeSourcePath, StringComparison.OrdinalIgnoreCase)) { dataFileInfo.Text = "不能导出覆盖源文件，请选择其他目标。"; return; }
        fileExporting = true; resultsView.Enabled = false; fileExport.Enabled = false; var clock = Stopwatch.StartNew();
        try
        {
            var format=details?"details":"accountPasswordBundle";
            var export = await ApiAsync<FileExportView>($"/files/{currentDataFile.Id}/exports?category={category}&format={format}", HttpMethod.Post);
            if (export is null) return; activeExportId = export.Id;RunLog.Info("export","job-created",$"exportId={export.Id} rows={export.TotalRows}");fileExportCancel.Enabled = true;
            while (export.State == "Running")
            {
                fileExportBar.Value = (int)Math.Clamp(export.Percent * 10, 0, 1000);
                fileExportInfo.Text = $"导出生成 {export.Percent:N1}% · {export.RowsWritten:N0}/{export.TotalRows:N0} 行 · {export.BytesWritten / 1048576d:N1} MiB · {export.MiBPerSecond:N1} MiB/s";
                await Task.Delay(500); export = await ApiAsync<FileExportView>("/file-exports/" + activeExportId) ?? throw new IOException();
            }
            if (export.State != "Completed") {RunLog.Warn("export","job-terminal",$"exportId={export.Id} state={export.State} error={DisplayText(export.Error)}");fileExportInfo.Text = "导出 " + export.State + "：" + DisplayText(export.Error); return; }
            activeExportId = ""; fileExportCancel.Enabled = false;
            var ticket = await ApiAsync<JsonElement>("/file-exports/" + export.Id + "/download-ticket", HttpMethod.Post);
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
            using var request = OfflineTaskUiHost.DesktopDownloadRequest.Create(baseUrl, ticket.GetProperty("url").GetString() ?? "", adminKey);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead); response.EnsureSuccessStatusCode();
            var destination=export.Name.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)&&!picker.FileName.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)?Path.ChangeExtension(picker.FileName,".zip"):picker.FileName;
            if(!string.Equals(destination,picker.FileName,StringComparison.OrdinalIgnoreCase)&&File.Exists(destination)&&MessageBox.Show(this,"含异常行的导出为ZIP，目标已存在，是否覆盖？\n"+destination,"确认覆盖",MessageBoxButtons.YesNo,MessageBoxIcon.Warning)!=DialogResult.Yes)return;
            await using var stream = await response.Content.ReadAsStreamAsync(); await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true);
            var buffer = new byte[65536]; var last = 0L; int n;
            while ((n = await stream.ReadAsync(buffer)) > 0) { await output.WriteAsync(buffer.AsMemory(0,n)); if (clock.ElapsedMilliseconds - last < 500) continue; last = clock.ElapsedMilliseconds; fileExportBar.Value = export.BytesWritten > 0 ? (int)Math.Clamp(output.Length * 1000d / export.BytesWritten,0,1000) : 1000; fileExportInfo.Text = $"下载 {output.Length / 1048576d:N1}/{export.BytesWritten / 1048576d:N1} MiB"; }
            fileExportBar.Value = 1000;fileExportInfo.Text = $"导出完成 {output.Length / 1048576d:N1} MiB · {clock.Elapsed.TotalSeconds:N1}s · SHA256 {export.Sha256[..12]}…"+(export.RejectedRows>0?$" · 不完整数据 {export.RejectedRows:N0} 行已单列到ZIP异常行清单":"");RunLog.Info("export","completed",$"exportId={export.Id} bytes={output.Length} elapsedMs={clock.ElapsedMilliseconds}");
        }
        catch(Exception error){RunLog.Error("export","failed",error,$"exportId={activeExportId}");dataFileInfo.Text = "导出未完成，请检查源文件是否变化、服务器状态及写入权限；详情见 data\\run.log。"; }
        finally { fileExporting = false; resultsView.Enabled = true; fileExport.Enabled = true; fileExportCancel.Enabled = false; activeExportId = ""; }
    }
}

