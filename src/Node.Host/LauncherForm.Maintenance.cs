using System.Windows.Forms;
using Node.Contracts;
namespace Node.Host;
internal sealed partial class LauncherForm
{
    private readonly CheckBox debugMode=new(){Text="调试模式（额外记录设备/代理/请求轨迹）",AutoSize=true,Checked=false};
    private readonly Button clearDataButton=new(){Text="清理数据",AutoSize=true,ForeColor=System.Drawing.Color.Firebrick};
    // v30: the window shows exactly one task - the one this process started.
    // There is no history list, no task switcher and no resumable old progress.
    private readonly Label currentTaskLabel=new(){Text="当前任务 · 选择文件开始",AutoSize=true,MaximumSize=new System.Drawing.Size(285,0),ForeColor=System.Drawing.Color.SlateGray};
    private bool clearingData;
    private async Task ClearDataAsync()
    {
        if(clearingData||currentDataFile?.State=="Running"||fileExporting||fileStarting||registeringFile)return;
        if(MessageBox.Show(this,"永久清理本次运行的任务缓存、结果索引、导出缓存和调试日志。\n外部原始TXT及代理设置保留；需要的历史结果请先用命令行导出。此操作不可撤销，是否继续？","清理数据",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        clearingData=true;fileSelectionEpoch++;UpdateButtons();
        try
        {
            await ApiAsync<object>("/files/clear",HttpMethod.Post,new ClearDataRequest{Confirm=true});
            categoryPreviewCache.Clear();previewCacheTask="";currentDataFile=null;nativeSourcePath="";fileInputFailed=false;dataPage=1;fileRowsStamp="";activeExportId="";
            fileGrid.Rows.Clear();filePageInfo.Text="第1页 · 0行";filePrevious.Enabled=fileNext.Enabled=fileExport.Enabled=false;runProgress.Value=0;
            foreach(var key in MetricKeys)metricLabels[key].Text=key==MetricKeys[3]?"—":"0";
            dataFileInfo.Text="缓存和结果索引已清理；请选择TXT。";currentTaskLabel.Text="当前任务 · 未选择文件";tableTitle.Text="当前任务结果";progressCaption.Text="未选择文件";stageCaption.Text="尚未开始验证";hourlyRateCaption.Text="每小时处理量：—";operationResult.Text="清理完成；外部TXT和代理设置保留。";
        }
        catch{operationResult.Text="清理未完成：请先停止任务/上传/导出，检查磁盘权限后重试。";}
        finally{clearingData=false;UpdateButtons();}
    }
}
