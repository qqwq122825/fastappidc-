using System.Net.Http;
using Node.Contracts;
namespace Node.Host;
internal sealed partial class LauncherForm
{
    private async Task CancelCurrentOperationAsync()
    {
        try
        {
            if(activeExportId.Length>0){await ApiAsync<FileExportView>("/file-exports/"+activeExportId+"/cancel",HttpMethod.Post);return;}
            var starting=fileStarting;
            if(starting)
            {
                try{fileStartCancellation?.Cancel();}catch(ObjectDisposedException){}
                // The server may have assigned a new task id just before the start
                // response was cancelled. Resolve current instead of cancelling the
                // obsolete preflight id and leaving an orphaned running task.
                currentDataFile=await ApiAsync<DataFileView>("/files/current");
            }
            if(currentDataFile is not null)currentDataFile=await ApiAsync<DataFileView>("/files/"+currentDataFile.Id+"/cancel",HttpMethod.Post);
            if(starting)operationResult.Text="已取消启动；已领取账号按原规则完成后停止。";
            UpdateButtons();
        }
        catch{operationResult.Text="停止未确认，请刷新。";}
    }
}
