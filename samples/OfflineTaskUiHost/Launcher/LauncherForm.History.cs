using System.Windows.Forms;
using Node.Contracts;
namespace Node.Host;
internal sealed partial class LauncherForm
{
    private readonly CheckBox debugMode=new(){Text="调试模式（额外记录设备/代理/请求轨迹）",AutoSize=true,Checked=false};
    private readonly Button clearDataButton=new(){Text="清理数据",AutoSize=true,ForeColor=System.Drawing.Color.Firebrick};
    private readonly Label historyContext=new(){Text="当前任务 · 选择文件开始",AutoSize=true,MaximumSize=new System.Drawing.Size(285,0),ForeColor=System.Drawing.Color.SlateGray};
    private bool viewingHistory,clearingData;
    private readonly ComboBox historyList=new(){DropDownStyle=ComboBoxStyle.DropDownList,AccessibleName="历史任务",Width=285};
    private List<TaskHistoryItem> historyItems=[];
    private readonly Button historyOlder=new(){Text="更早任务",AutoSize=true};private readonly Button historyNewer=new(){Text="较新任务",AutoSize=true};
    private static string HistoryTime(string utc)=>DateTimeOffset.TryParse(utc,out var value)?value.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss"):"旧任务";
    private async Task ClearDataAsync()
    {
        if(clearingData||currentDataFile?.State=="Running"||fileExporting||fileStarting||registeringFile)return;
        if(MessageBox.Show(this,"永久清理所有历史任务、上传缓存、结果索引、导出缓存、调试日志和数据库记录。\n外部原始TXT及代理设置保留。此操作不可撤销，是否继续？","清理数据",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        clearingData=true;fileSelectionEpoch++;UpdateButtons();
        try
        {
            await ApiAsync<object>("/files/clear",HttpMethod.Post,new ClearDataRequest{Confirm=true});
            categoryPreviewCache.Clear();previewCacheTask="";currentDataFile=null;nativeSourcePath="";viewingHistory=false;fileInputFailed=false;dataPage=1;fileRowsStamp="";activeExportId="";
            historyItems.Clear();historyList.Items.Clear();
            fileGrid.Rows.Clear();filePageInfo.Text="第1页 · 0行";filePrevious.Enabled=fileNext.Enabled=fileExport.Enabled=false;runProgress.Value=0;
            foreach(var key in MetricKeys)metricLabels[key].Text=key==MetricKeys[3]?"—":"0";
            dataFileInfo.Text="缓存和数据库记录已清理；请选择TXT。";historyContext.Text="当前任务 · 未选择文件";tableTitle.Text="当前任务结果";progressCaption.Text="未选择文件";stageCaption.Text="尚未开始验证";hourlyRateCaption.Text="每小时处理量：—";operationResult.Text="清理完成：历史0、缓存0；外部TXT和代理设置保留。";
        }
        catch{operationResult.Text="清理未完成：请先停止任务/上传/导出，检查磁盘权限后重试。";}
        finally{clearingData=false;UpdateButtons();}
    }
    internal object HistoryUiContract(string? screenshot=null)=>HistoryPageContract(screenshot);
}
