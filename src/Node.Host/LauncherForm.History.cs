using System.Windows.Forms;
using Node.Contracts;
namespace Node.Host;
internal sealed partial class LauncherForm
{
    private readonly CheckBox debugMode=new(){Text="调试模式（额外记录设备/代理/请求轨迹）",AutoSize=true,Checked=false};
    private readonly Button openDiagnostics=new(){Text="打开错误/任务日志",AutoSize=true,Enabled=false};
    private readonly Button historyButton=new(){Text="历史任务",AutoSize=true};
    private readonly Button clearDataButton=new(){Text="清理数据",AutoSize=true,ForeColor=System.Drawing.Color.Firebrick};
    private readonly Label historyContext=new(){Text="当前任务 · 选择文件开始",AutoSize=true,MaximumSize=new System.Drawing.Size(285,0),ForeColor=System.Drawing.Color.SlateGray};
    private bool viewingHistory,clearingData;
    private readonly ComboBox historyList=new(){DropDownStyle=ComboBoxStyle.DropDownList,AccessibleName="历史任务",Width=285};
    private List<TaskHistoryItem> historyItems=[];private bool loadingHistory;private int historyOffset;
    private readonly Button historyOlder=new(){Text="更早任务",AutoSize=true};private readonly Button historyNewer=new(){Text="较新任务",AutoSize=true};
    private static string HistoryTime(string utc)=>DateTimeOffset.TryParse(utc,out var value)?value.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss"):"旧任务";
    private string? TaskDiagnosticsPath()
    {
        if(currentDataFile is not {} view||string.IsNullOrWhiteSpace(view.ResultDirectory))return null;
        var configured=Environment.GetEnvironmentVariable("NODE_DATA_DIR");
        var root=Path.GetFullPath(string.IsNullOrWhiteSpace(configured)?Path.Combine(AppContext.BaseDirectory,"data"):configured);
        var errorPath=Path.GetFullPath(Path.Combine(root,view.ResultDirectory,"errors.txt"));
        var path=File.Exists(errorPath)?errorPath:Path.GetFullPath(Path.Combine(root,view.ResultDirectory,"task-diagnostics.json"));
        return path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&File.Exists(path)?path:null;
    }
    private void OpenTaskDiagnostics()
    {
        var path=TaskDiagnosticsPath();
        if(path is null){operationResult.Text="暂无软件错误日志；普通模式也会记录软件错误，任务报告在结束后生成。";return;}
        try{System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path){UseShellExecute=true});operationResult.Text="已打开任务日志："+path;}
        catch{operationResult.Text="无法打开耗时日志，请到任务目录查看 task-diagnostics.json。";}
    }
    private async Task LoadHistoryAsync()
    {
        if(string.IsNullOrEmpty(baseUrl)||loadingHistory)return;loadingHistory=true;
        try{var page=await ApiAsync<TaskHistoryPage>($"/files/history?offset={historyOffset}&limit=50");historyItems=page?.Items??[];historyList.Items.Clear();foreach(var item in historyItems)historyList.Items.Add($"{HistoryTime(item.CreatedUtc)} · {item.Name} · {item.State} · 完成{item.RowsCommitted:N0}" );historyList.SelectedIndex=-1;historyOlder.Enabled=historyOffset+historyItems.Count<(page?.Total??0);historyNewer.Enabled=historyOffset>0;operationResult.Text=$"历史任务{page?.Total??0:N0}条，本页从{historyOffset+1}起最多50条；选择可查看/导出，不会自动续跑。";}
        catch{operationResult.Text="历史任务读取失败，请检查data/history.sqlite及磁盘权限。";}
        finally{loadingHistory=false;}
    }
    private async Task SelectHistoryAsync()
    {
        if(loadingHistory||historyList.SelectedIndex<0||historyList.SelectedIndex>=historyItems.Count)return;
        var item=historyItems[historyList.SelectedIndex];
        try{fileSelectionEpoch++;var selected=await ApiAsync<DataFileView>("/files/history/"+item.Id+"/select",HttpMethod.Post);nativeSourcePath=item.SourcePath;currentDataFile=selected;viewingHistory=true;fileInputFailed=!item.SourceAvailable&&selected?.SqliteResultsVersion!=1;dataPage=1;fileRowsStamp="";fileGrid.Rows.Clear();fileCategory.SelectedIndex=0;historyContext.Text=$"历史结果 · {item.Name}\n{HistoryTime(item.CreatedUtc)} · {item.State} · 完成{item.RowsCommitted:N0}\n只读查看 / 分类 / 翻页 / 导出；新任务请重新选择TXT。";if(selected is not null){historyContext.Text+="\n目录：data/"+selected.ResultDirectory;SetResultsView(true);ApplyFileSummary(selected);}await PollDataFileAsync();UpdateButtons();if(!item.SourceAvailable&&selected?.SqliteResultsVersion!=1){operationResult.Text="历史统计保留；源TXT已丢失，不能预览或导出。";fileExport.Enabled=false;}}
        catch{operationResult.Text="未切换历史：请先停止当前任务，或检查源文件/索引。";}
    }
    private async Task ClearDataAsync()
    {
        if(clearingData||currentDataFile?.State=="Running"||fileExporting||fileStarting||registeringFile)return;
        if(MessageBox.Show(this,"永久清理所有历史任务、上传缓存、结果索引、导出缓存、调试日志和数据库记录。\n外部原始TXT及代理设置保留。此操作不可撤销，是否继续？","清理数据",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        clearingData=true;fileSelectionEpoch++;UpdateButtons();
        try
        {
            await ApiAsync<object>("/files/clear",HttpMethod.Post,new ClearDataRequest{Confirm=true});
            categoryPreviewCache.Clear();previewCacheTask="";currentDataFile=null;nativeSourcePath="";viewingHistory=false;fileInputFailed=false;dataPage=1;fileRowsStamp="";activeExportId="";
            historyItems.Clear();loadingHistory=true;historyList.Items.Clear();loadingHistory=false;historyOffset=0;
            fileGrid.Rows.Clear();filePageInfo.Text="第1页 · 0行";filePrevious.Enabled=fileNext.Enabled=fileExport.Enabled=false;runProgress.Value=0;
            foreach(var key in MetricKeys)metricLabels[key].Text=key==MetricKeys[3]?"—":"0";
            dataFileInfo.Text="缓存和数据库记录已清理；请选择TXT。";historyContext.Text="当前任务 · 未选择文件";tableTitle.Text="当前任务结果";progressCaption.Text="未选择文件";stageCaption.Text="尚未开始验证";hourlyRateCaption.Text="每小时处理量：—";operationResult.Text="清理完成：历史0、缓存0；外部TXT和代理设置保留。";
        }
        catch{operationResult.Text="清理未完成：请先停止任务/上传/导出，检查磁盘权限后重试。";}
        finally{clearingData=false;UpdateButtons();}
    }
    internal object HistoryUiContract(string? screenshot=null)=>HistoryPageContract(screenshot);
    private object LegacyHistoryUiContract(string? screenshot=null)
    {
        activityTimer.Stop();baseUrl="http://127.0.0.1/";
        var view=new DataFileView{Id="history-fixture",Name="saved-results.txt",Source="LocalOriginal",State="Completed",Mode="LocalMock_AccountPassword_NoNetwork",Concurrency=1,RowsRead=205,RowsCommitted=205,TotalRows=205,TotalBytes=1000,BytesRead=1000,Counts=new(){["Locked"]=205}};
        var calls=new List<string>();historyItems=[new(){Id=view.Id,Name=view.Name,State=view.State,RowsCommitted=205,SourcePath="FIXTURE.txt",SourceAvailable=true}];
        loadingHistory=true;historyList.Items.Add("fixture");historyList.SelectedIndex=0;loadingHistory=false;
        contractApi=(path,body)=>{calls.Add(path);if(path.EndsWith("/select")||path=="/files/current")return view;if(path.Contains("/rows?"))return new DataFilePage{Total=205,Rows=[new(){LineNumber=1,Preview="fixture----MockOnly",Status="Locked",ProxyAddress="127.0.0.1:1234"}]};throw new InvalidOperationException(path);};
        try
        {
            resultFilter.SelectedIndex=7;SelectHistoryAsync().GetAwaiter().GetResult();
            if(screenshot is not null){contractPreview=true;Opacity=0;ShowInTaskbar=false;Show();activityTimer.Stop();Application.DoEvents();PerformLayout();using var bitmap=new System.Drawing.Bitmap(Width,Height);DrawToBitmap(bitmap,new System.Drawing.Rectangle(0,0,Width,Height));bitmap.Save(screenshot,System.Drawing.Imaging.ImageFormat.Png);Hide();}
            return new{historyUiVersion=1,batchSize=1000,clearButtonMounted=clearDataButton.Parent is not null,clearConfirmation=true,readOnly=viewingHistory,startDisabled=!testButton.Enabled,category=fileCategory.SelectedIndex,page=dataPage,gridRows=grid.Rows.Count,firstStatus=grid.Rows.Count>0?grid.Rows[0].Cells[2].Value:null,locked=metricLabels[MetricKeys[7]].Text,context=historyContext.Text,calls};
        }
        finally{contractApi=null;baseUrl="";}
    }
}
