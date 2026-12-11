using System.Drawing;
using System.Windows.Forms;
using Node.Contracts;
using Node.Engine.Apple;

namespace Node.Host;

internal sealed partial class LauncherForm
{
    /// <summary>DataGridView 没有公开的 DoubleBuffered；不打开时每次刷新都会整表重绘（界面卡顿）。</summary>
    private static void EnableGridDoubleBuffering(DataGridView view)
        => typeof(DataGridView).InvokeMember("DoubleBuffered",
            System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.SetProperty,
            null,view,new object[]{true});
    private void ConfigureResultColumns(bool file)
    {
        EnableGridDoubleBuffering(grid);
        grid.CurrentCell = null; grid.Rows.Clear(); grid.Columns.Clear(); nodeRows.Clear();
        var columns = file
            ? new (string,string,int)[] { ("number","#",60),("account","账号",160),("password","密码",160),("state","状态",110),("verificationElapsed","验证耗时",90),("srpCompute","SRP计算耗时",90),("timeoutCount","超时次数",75),("deviceId","设备ID（缩略）",135),("deviceModel","设备型号",135),("deviceOs","OS版本",140),("deviceUsage","使用",70),("http","HTTP",65),("businessCode","业务码",150),("webReview","阶段",90),("reason","原因",180),("appleRawReason","苹果原始原因",220),("timeoutDetail","超时详情",200) }
            : new (string,string,int)[] { ("number","#",45),("kind","协议",70),("address","代理入口",155),("google","Google",90),("http","HTTP",60),("exit","出口 IP",145),("elapsed","耗时",85),("note","说明",170) };
        foreach (var (name,title,width) in columns) grid.Columns.Add(new DataGridViewTextBoxColumn { Name=name,HeaderText=title,Width=width,SortMode=DataGridViewColumnSortMode.NotSortable });
        if(file)
        {
            var weights=new float[]{4,13,13,9,7,7,6,10,10,11,5,5,9,7,12,15,13};var minimums=new[]{35,100,100,95,75,80,65,105,100,110,45,45,80,65,95,140,95};
            for(var i=0;i<grid.Columns.Count;i++){grid.Columns[i].AutoSizeMode=DataGridViewAutoSizeColumnMode.Fill;grid.Columns[i].FillWeight=weights[i];grid.Columns[i].MinimumWidth=minimums[i];}grid.RowTemplate.Height=30;return;
        }
        var fill = grid.Columns[file ? "account" : "note"]!; fill.AutoSizeMode=DataGridViewAutoSizeColumnMode.Fill;fill.MinimumWidth=file?240:150;grid.RowTemplate.Height=30;
    }
    private void SetResultsView(bool file)
    {
        dataResultsView=true; if(currentDataFile is not null)ApplyFileSummary(currentDataFile);
    }
    private static string FilePhaseText(DataFileView view) => view.Stopping?"停止中（不再领取新账号，等待已领取线程全部完成并入库）":view.Paused?"已暂停（不再领取新账号，已领取线程继续完成并入库）":!view.ValidationStarted
        ? view.State switch { "Ready"=>"快速可读性检查通过（账号----密码），点击开始验证", "Running"=>"扫描中，尚未开始验证", "Completed"=>"文件已就绪，点击开始验证", "Cancelled"=>"扫描已停止，可直接流式验证", _=>"文件未就绪："+DisplayText(view.Error) }
        : view.State switch { "Running"=>"验证中", "Completed"=>"验证完成，可分类导出", "Cancelled" or "Interrupted"=>$"已完成 {view.RowsCommitted:N0} 行；历史只读，重新选择TXT时建议从第 {Math.Max(1,view.StartRow)+view.RowsCommitted:N0} 行开始", _=>"验证未完成："+DisplayText(view.Error) };
    private void ApplyFileSummary(DataFileView view)
    {
        if(!dataResultsView)return;tableTitle.Text=viewingHistory?"历史结果 · "+view.Name:"当前任务结果";
        var prepared=view.Mode=="PreflightOnly_NoBusinessValidation";
        var poolWait=view.ProxyFlow&&view.State=="Running"&&view.ProxyPoolUsable==0?" · 全部线程等待补池":"";
        proxyPoolInfo.Text=view.ProxyFlow?$"{(view.LowIpMode?"低IP模式":"多IP模式")} · IP池状态：可用 {view.ProxyPoolUsable:N0}/{view.ProxyPoolTarget:N0} · 补池线 {view.ProxyPoolUsable:N0}/{view.ProxyPoolRefillFloor:N0} · 总入口 {view.ProxyPoolAvailable:N0} · 冷却 {view.ProxyPoolCooling:N0}\n入口故障 {view.ProxyEntryFailures:N0} · 已删除 {view.ProxyPoolEvicted:N0} · 业务超时 {view.BusinessTimeouts:N0} · 末尾队列 {view.DeferredRetriesCompleted:N0}/{view.DeferredTimeoutsQueued:N0} · 已解决 {view.DeferredRetriesResolved:N0} · {view.DeferredRetryPhase}{view.ProxyPoolState}{poolWait} {view.ProxyPoolError}":"IP池状态：未启用代理。";
        var keys=new[]{"PasswordCorrect","PasswordIncorrect","NotActivated","Locked","TwoFactor","NotExists","Timeout","Other"};
        var partialTotal=view.TotalRows==0&&view.RowsRead.GetValueOrDefault()>0;
        var titles=new[]{"总数","已返回","剩余","速度","密码正确","密码错误","未激活","锁定","双重验证","不存在","超时","其他"};
        var complete=view.ValidationStarted?(view.State=="Running"?Math.Max(view.RowsCommitted,view.RowsFinished):view.RowsCommitted):0;
        var total=Math.Max(view.RowsRead??view.TotalRows,complete);
        var values=new[]{DashboardNumbers.Count(total)+(partialTotal?"+":""),DashboardNumbers.Count(complete),view.ValidationStarted?DashboardNumbers.Count(Math.Max(0,total-complete))+(partialTotal?"+":""):"0",view.ValidationStarted?view.RowsPerSecond.ToString("N1"):"—"}.Concat(keys.Select(k=>DashboardNumbers.Count(view.Counts.GetValueOrDefault(k)))).ToArray();
        for(var i=0;i<MetricKeys.Length;i++){metricTitles[MetricKeys[i]].Text=titles[i];metricLabels[MetricKeys[i]].Text=values[i];metricCells[MetricKeys[i]].Visible=true;var exact=i==0?total:i==1?complete:i==2?Math.Max(0,total-complete):i>=4?view.Counts.GetValueOrDefault(keys[i-4]):0;metricCountTips.SetToolTip(metricLabels[MetricKeys[i]],i==3?"条/秒（原始速度）":exact.ToString("N0",System.Globalization.CultureInfo.InvariantCulture)+" 条");}
        var otherCategories=view.Counts.Where(p=>!keys.Contains(p.Key)).Sum(p=>p.Value);
        metricCountTips.SetToolTip(metricLabels["completed"],$"已返回 {complete:N0} · 已提交 {view.RowsCommitted:N0} · 待提交 {Math.Max(0,complete-view.RowsCommitted):N0} · 其余分类 {otherCategories:N0}（跳过/解析/空行/编码/超长）");
        hourlyRateCaption.Text=TaskRateText.Format(view);
        if(fileExporting)return;
        var percent=view.ValidationStarted&&total>0?complete*100d/total:view.TotalBytes>0?view.BytesRead*100d/view.TotalBytes:view.State=="Completed"?100:0;
        runProgress.Value=(int)Math.Clamp(percent*10,0,1000);progressCaption.Text=view.ValidationStarted?$"{view.Name} · {FilePhaseText(view)} · {percent:N1}% · 已返回 {complete:N0} 行":$"{view.Name} · {FilePhaseText(view)} · 尚未读取账号行";
        var liveCommit=view.State=="Running"?$" · 已入表{view.RowsCommitted:N0}/等待前序{view.ResultsAwaitingCommit:N0}"+(view.RowsRecovered>0?$"/占位{view.RowsRecovered:N0}":""):view.RowsRecovered>0?$" · 其中{view.RowsRecovered:N0}行未回传结果（占位，可重跑）":"";
        var latest=view.LatestIssue.Length>0?(view.LatestIssueRow>0?$" · 最新异常第{view.LatestIssueRow:N0}行：{DisplayText(view.LatestIssue)}":$" · 最新异常：{DisplayText(view.LatestIssue)}"):"";
        var active=view.ActiveStages.Count==0?"":$" · 活动阶段（含设备准备）{string.Join(" / ",view.ActiveStages.Take(5).Select(item=>$"{DisplayText(item.Key)}:{item.Value}"))}";
        stageCaption.Text=view.ValidationStarted?$"累计平均速度（返回数÷验证耗时） · SRP {DisplayText(view.SrpBackend)} · 并发（账号处理中/配置）{view.InFlight}/{view.Concurrency} · 预读窗口{view.QueueCapacity:N0} · 设备身份{view.DeviceIdentities}/空闲{view.DeviceIdle}/使用{view.DeviceLeased}/准备{view.DeviceRegistering}{active}{liveCommit} · 已跳过 {view.AccountsSkipped:N0}（成功账号重复） · 峰值 {view.PeakInFlight} · CPU {view.CpuAveragePercent:N2}% · 内存 {view.WorkingSetBytes/1048576d:N1}MiB · 累计平均 {view.RowsPerSecond:N1}条/s{latest} · {DisplayText(view.Error)}":prepared?$"文件已登记；未预载账号。点击开始验证后按可用内存自适应预读（最低10万行；高内存最多1亿行并尽量提前读到文件结束）。":$"尚未开始验证 · 内存 {view.WorkingSetBytes/1048576d:N1}MiB · {DisplayText(view.Error)}";
    }
    // Purpose-built, no-window/no-backend layout contract for the packaged executable.
    internal object LayoutContract()
    {
        activityTimer.Stop();
        int Count<T>(Control root) where T:Control => (root is T?1:0)+root.Controls.Cast<Control>().Sum(c=>Count<T>(c));
        int Buttons(Control root,string text) => (root is Button b&&b.Text==text?1:0)+root.Controls.Cast<Control>().Sum(c=>Buttons(c,text));
        var proxyColumns=Array.Empty<string>();
        currentDataFile=new(){Id="layout-fixture",Name="synthetic.txt",State="Completed",TotalBytes=205,BytesRead=205,TotalRows=205,RowsCommitted=205};
        SetResultsView(true);var dataColumns=grid.Columns.Cast<DataGridViewColumn>().Select(c=>c.Name).ToArray();
        var summary=(TableLayoutPanel)metricCells["total"].Parent!;
        var result=new{tables=Count<DataGridView>(this),exportButtons=Buttons(this,"导出"),previousButtons=Buttons(this,"上一页"),nextButtons=Buttons(this,"下一页"),proxyColumns,dataColumns,dataColumnTitles=grid.Columns.Cast<DataGridViewColumn>().Select(c=>c.HeaderText).ToArray(),summaryColumns=summary.ColumnCount,summaryRows=summary.RowCount,firstRow=MetricKeys.Take(4).Select(k=>summary.GetPositionFromControl(metricCells[k]).Column).ToArray(),mode=dataResultsView?"data":"proxy",pageSize=100,startsBackend=false};
        SetResultsView(false);return result;
    }
    internal object DataTaskContract()
    {
        activityTimer.Stop();
        var buttonLabels=new[]{testButton.Text,pauseTask.Text,cancelBatch.Text};
        var averageSpeedPhases=new List<object>();
        void AveragePhase(DataFileView view){ApplyFileSummary(view);averageSpeedPhases.Add(new{state=view.State,value=metricLabels["rate"].Text,elapsedMs=view.ElapsedMs,completed=view.RowsCommitted,average=view.RowsPerSecond,current=view.CurrentRowsPerSecond,hourly=hourlyRateCaption.Text,hourlyBelowAverage=hourlyRateCaption.Parent==stageCaption.Parent&&((TableLayoutPanel)stageCaption.Parent!).GetRow(hourlyRateCaption)==((TableLayoutPanel)stageCaption.Parent!).GetRow(stageCaption)+1});}
        var averageBase=new DataFileView{Mode="LocalMock_AccountPassword_NoNetwork",Concurrency=40,State="Running",RowsRead=300,RowsCommitted=100,ElapsedMs=2500,RowsPerSecond=40,CurrentRowsPerSecond=42.5};
        AveragePhase(new(){Mode="PreflightOnly_NoBusinessValidation",State="Ready"});
        AveragePhase(new(){Mode="ParseOnly_NoBusinessValidation",State="Running",RowsPerSecond=99999});
        AveragePhase(averageBase);
        AveragePhase(averageBase with{RowsCommitted=250,ElapsedMs=5000,RowsPerSecond=50,CurrentRowsPerSecond=999});
        AveragePhase(averageBase with{State="Cancelled",RowsCommitted=250,ElapsedMs=5000,RowsPerSecond=50,CurrentRowsPerSecond=0});
        AveragePhase(averageBase with{State="Completed",RowsCommitted=111,ElapsedMs=2000,RowsPerSecond=55.5,CurrentRowsPerSecond=0});
        object ProgressPhase()=>new{titles=MetricKeys.Take(4).Select(k=>metricTitles[k].Text).ToArray(),values=MetricKeys.Take(4).Select(k=>metricLabels[k].Text).ToArray()};
        var pending=new DataFileView{Id="progress",Mode="PreflightOnly_NoBusinessValidation",State="Ready",RowsRead=0,PreflightRows=1};ApplyFileSummary(pending);
        var progressPhases=new List<object>{ProgressPhase()};
        var progress=pending with{Mode="LocalMock_AccountPassword_NoNetwork",State="Running",Concurrency=2000,RowsRead=80,RowsCommitted=30,TotalRows=100000,CurrentRowsPerSecond=12.5};ApplyFileSummary(progress);progressPhases.Add(ProgressPhase());
        ApplyFileSummary(progress with{RowsRead=100,RowsCommitted=35});progressPhases.Add(ProgressPhase());
        ApplyFileSummary(progress with{RowsRead=100,RowsCommitted=100,State="Completed"});progressPhases.Add(ProgressPhase());
        ApplyFileSummary(pending);
        var parse=new DataFileView{Id="contract",Name="synthetic.txt",Mode="ParseOnly_NoBusinessValidation",State="Running",TotalBytes=100,BytesRead=50,TotalRows=100,RowsCommitted=50,CurrentRowsPerSecond=99999,RowsPerSecond=88888};
        // Detach only this metric to inspect its own visibility without showing a window.
        object RemainingPhase(){var cell=metricCells["remaining"];var parent=(TableLayoutPanel)cell.Parent!;var position=parent.GetPositionFromControl(cell);parent.Controls.Remove(cell);var visible=cell.Visible;parent.Controls.Add(cell,position.Column,position.Row);return new{visible,value=metricLabels["remaining"].Text};}
        var remainingPhases=new List<object>{RemainingPhase()};
        ApplyFileSummary(parse);var parseRunningSpeed=metricLabels["rate"].Text;var parseAverage=stageCaption.Text.Contains("平均");
        remainingPhases.Add(RemainingPhase());
        var ready=parse with{State="Completed",BytesRead=100,RowsCommitted=100};ApplyFileSummary(ready);var readySpeed=metricLabels["rate"].Text;
        remainingPhases.Add(RemainingPhase());
        var active=ready with{Mode="LocalMock_AccountPassword_NoNetwork",Concurrency=2000,State="Running",CurrentRowsPerSecond=42.5,RowsPerSecond=40};ApplyFileSummary(active);var activeSpeed=metricLabels["rate"].Text;
        ApplyFileSummary(active with{RowsCommitted=50});remainingPhases.Add(RemainingPhase());
        ApplyFileSummary(active with{State="Completed"});remainingPhases.Add(RemainingPhase());
        ApplyFileSummary(parse);remainingPhases.Add(RemainingPhase());
        var prepared=ready with{State="Ready",Mode="PreflightOnly_NoBusinessValidation",TotalRows=0,RowsRead=0,RowsCommitted=0,PreflightRows=1,PreflightBytes=0};ApplyFileSummary(prepared);
        var preflightUi=new{speed=metricLabels["rate"].Text,total=metricLabels["total"].Text,remaining=RemainingPhase(),caption=FilePhaseText(prepared)};
        var calls=new List<string>();FileSimulationRequest? startedRequest=null;currentDataFile=prepared;sourceUrl.Text="http://usapi.udealproxy.com:7777/iplist?fixture=contract";baseUrl="http://127.0.0.1/";
        contractApi=(path,body)=>{calls.Add(path);if(path=="/proxy-api/settings")return System.Text.Json.JsonSerializer.SerializeToElement(new{saved=true});if(path.EndsWith("/simulate")){startedRequest=(FileSimulationRequest)body!;return active;}if(path=="/files/current")return active;if(path.Contains("/rows?"))return new DataFilePage();throw new InvalidOperationException(path);};
        var skipOptionDefaultChecked=skipAfterAccountSuccess.Checked;var lowIpModeDefaultChecked=lowIpMode.Checked;
        FileSimulationRequest? uncheckedRequest=null;
        bool skipOptionLockedDuringRun;bool lowIpModeLockedDuringRun;bool settingsSaveSeparateFromTaskStatus;string settingsSaveStatus;
        try
        {
            operationResult.Text="TASK_STATUS_FIXTURE";settingsResult.Text="";SaveSettingsAsync(true).GetAwaiter().GetResult();settingsSaveSeparateFromTaskStatus=operationResult.Text=="TASK_STATUS_FIXTURE";settingsSaveStatus=settingsResult.Text;
            StartDataSimulationAsync().GetAwaiter().GetResult();
            uncheckedRequest=startedRequest;
            skipOptionLockedDuringRun=!skipAfterAccountSuccess.Enabled;lowIpModeLockedDuringRun=!lowIpMode.Enabled;
            currentDataFile=prepared;skipAfterAccountSuccess.Checked=true;lowIpMode.Checked=false;
            StartDataSimulationAsync().GetAwaiter().GetResult();
        }
        finally{skipAfterAccountSuccess.Checked=skipOptionDefaultChecked;lowIpMode.Checked=lowIpModeDefaultChecked;contractApi=null;baseUrl="";}
        var layout=LayoutContract();
        int Named(Control c,string text)=>(c is Label l&&l.Text.Contains(text)?1:0)+c.Controls.Cast<Control>().Sum(x=>Named(x,text));
        bool Mounted(Control c,string text)=>c.Text==text||c.Controls.Cast<Control>().Any(x=>Mounted(x,text));
        var plan=new Node.Engine.ProxySlotPlan(2000,1000);var nodeSlots=new int[plan.NodeCount];for(var slot=0;slot<plan.Concurrency;slot++)nodeSlots[plan.NodeIndex(slot)]++;
        return new{updateButtonMounted=updateButton.Parent is not null,lowIpModeContractVersion=1,lowIpModeMounted=lowIpMode.Parent is not null,lowIpModeDefaultChecked,startLowIpMode=uncheckedRequest?.LowIpMode,multiIpRequest=startedRequest?.LowIpMode==false,lowIpModeLockedDuringRun,successSkipInlineCaption=stageCaption.Text.Contains("已跳过")&&!MetricKeys.Contains("successSkipped"),srpBackendContractVersion=1,srpBackend=SrpModularArithmetic.BackendName,resumeContractVersion=1,accountSuccessSkipContractVersion=1,settingsSaveSeparateFromTaskStatus,settingsSaveStatus,settingsStatusMounted=settingsResult.Parent is not null,startSkipAfterAccountSuccess=uncheckedRequest?.SkipAfterAccountSuccess,skipOptionMounted=skipAfterAccountSuccess.Parent is not null,skipOptionDefaultChecked,checkedSkipAfterAccountSuccess=startedRequest?.SkipAfterAccountSuccess,skipOptionLockedDuringRun,skipStatusLabel=FileStatus("Skipped"),stageTimeoutContractVersion=2,retryControlMounted=retryCount.Parent is not null,timeoutControlMounted=timeoutSeconds.Parent is not null,verificationElapsedColumn=layout.GetType().GetProperty("dataColumnTitles")?.GetValue(layout) is string[] columnTitles&&columnTitles.Contains("验证耗时"),srpComputeColumn=layout.GetType().GetProperty("dataColumnTitles")?.GetValue(layout) is string[] srpColumnTitles&&srpColumnTitles.Contains("SRP计算耗时"),timeoutCountColumn=layout.GetType().GetProperty("dataColumnTitles")?.GetValue(layout) is string[] timeoutColumnTitles&&timeoutColumnTitles.Contains("超时次数"),uiDisplayCopy=new{title=Text,categories=resultFilter.Items.Cast<object>().Select(x=>x.ToString()).ToArray(),cells=FileCells(new DataFileRow{Account="模拟账号",Password="模拟密码",Status="PasswordCorrect",VerificationElapsedMs=1234,SrpComputeMicroseconds=12345,TimeoutCount=2,Reason="密码正确（模拟）",TimeoutDetail="模拟验证等待超时（未发送HTTP）"})},deviceCooldownControlMounted=deviceCooldownSeconds.Parent is not null,defaultDeviceCooldownSeconds=(int)deviceCooldownSeconds.Value,startDeviceCooldownSeconds=startedRequest?.DeviceCooldownSeconds,headerBrandMounted=Mounted(this,"数据模拟校验 · SOCKS5"),hideLinkMounted=Mounted(this,"隐藏链接"),devicePoolContractVersion=1,defaultDeviceMaxUses=(int)deviceMaxUses.Value,startUseDevicePool=startedRequest?.UseDevicePool,startDeviceMaxUses=startedRequest?.DeviceMaxUses,refreshMounted=refreshBatch.Parent is not null,compactFileInfo=DescribeInput(prepared),ttlDebugHistoryContractVersion=1,defaultDebug=debugMode.Checked,ttlSeconds=60,refillSeconds=1,historyButtonMounted=false,proxyPoolContractVersion=1,proxySwitchMounted=mockProxyFlow.Parent is not null,slotAllocation=new{concurrency=plan.Concurrency,nodes=plan.NodeCount,activeNodes=plan.ActiveNodes,minimum=plan.Minimum,maximum=plan.Maximum,totalSlots=nodeSlots.Sum(),nodeSlots},averageSpeedContractVersion=1,averageSpeedPhases,speedFileContractVersion=2,loadChunkRows=100000,dataOnly=true,layout,parseRunningSpeed,readySpeed,parseAverage,activeSpeed,remainingAlwaysVisible=true,remainingPhases,preflightUi,buttonLabels,progressPhases,phaseTexts=new[]{FilePhaseText(parse),FilePhaseText(ready),FilePhaseText(active),FilePhaseText(active with{State="Completed"})},startPaths=calls,startConcurrency=startedRequest?.Concurrency,startUseProxy=startedRequest?.UseProxyFlow,rowFormatValidation=startedRequest?.ValidateRowFormat,defaultMinDelayMs=startedRequest?.MinDelayMs,defaultMaxDelayMs=startedRequest?.MaxDelayMs,visibleDelayLabels=Named(this,"随机延迟"),proxyDetectionLabels=Named(this,"代理检测"),sourceSelectorMounted=resultsView.Parent is not null,startsRealBackend=false};
    }

}
