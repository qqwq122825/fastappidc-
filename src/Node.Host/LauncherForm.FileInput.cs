using System.Drawing;
using System.Windows.Forms;
using Node.Contracts;
using Node.Engine;

namespace Node.Host;
internal sealed partial class LauncherForm
{
    private readonly HashSet<Control> fileDropTargets=[];
    private bool fileInputFailed;
    private int fileSelectionEpoch;
    private static string InputSize(long n)=>n>=1073741824?$"{n/1073741824d:N2}GiB":n>=1048576?$"{n/1048576d:N2}MiB":$"{n/1024d:N1}KiB";
    private static string DescribeInput(DataFileView view) => $"{view.Name} · {InputSize(view.TotalBytes)} · {view.HeaderEncoding} · "+(view.State=="Ready"?"就绪":view.Paused?"已暂停":view.State=="Running"?"处理中":view.State=="Completed"?"已完成":"已停止");
    private static bool TryDroppedFile(IDataObject? data,out string path,out string error)
    {
        path="";error="请一次拖入1个TXT文件，不是文字或多个文件。";
        try
        {
            if(data?.GetData(DataFormats.FileDrop) is not string[] {Length:1} files)return false;
            path=Path.GetFullPath(files[0]);
            if(Directory.Exists(path)){error="不能拖入文件夹，请选择1个TXT文件。";return false;}
            if(!path.EndsWith(".txt",StringComparison.OrdinalIgnoreCase)){error="仅支持TXT数据文件；不支持ZIP、快捷方式或其他格式。";return false;}
            if(!File.Exists(path)){error="未找到该TXT文件，请确认文件仍存在。";return false;}
            error="";return true;
        }
        catch(Exception e)when(e is ArgumentException or IOException or NotSupportedException or System.Runtime.InteropServices.ExternalException){error="无法读取拖入的文件路径。";return false;}
    }
    private bool FileInputAvailable=>!closingUiActive&&!clearingData&&!registeringFile&&!fileStarting&&!fileExporting&&!string.IsNullOrEmpty(baseUrl)&&currentDataFile?.State!="Running";
    private void FileInputError(string error)
    {
        fileInputFailed=true;fileSelectionEpoch++;fileOpenProgress.Visible=false;dataFileInfo.ForeColor=Color.Firebrick;dataFileInfo.Text=error;UpdateButtons();
    }
    private async Task<bool> HandleDroppedFilesAsync(IDataObject? data)
    {
        if(!TryDroppedFile(data,out var path,out var error)){FileInputError(error);return false;}
        if(!FileInputAvailable){FileInputError("服务未就绪或任务正在运行；请等待/停止当前任务后再换文件。");return false;}
        await RegisterLocalDataFileAsync(path);return !fileInputFailed&&currentDataFile is not null;
    }
    private void WireFileDropTargets(Control control)
    {
        if(!fileDropTargets.Add(control))return;
        control.AllowDrop=true;
        control.DragEnter+=(sender,e)=>e.Effect=FileInputAvailable&&TryDroppedFile(e.Data,out _,out _)?DragDropEffects.Copy:DragDropEffects.None;
        control.DragDrop+=async(_,e)=>{await HandleDroppedFilesAsync(e.Data);};
        control.ControlAdded+=(_,e)=>{if(e.Control is not null)WireFileDropTargets(e.Control);};
        foreach(var child in control.Controls.Cast<Control>().ToArray())WireFileDropTargets(child);
    }
    internal object SpeedFileContract(string path)
    {
        activityTimer.Stop();var root=Path.Combine(Path.GetTempPath(),"node-ui-input-"+Guid.NewGuid().ToString("N"));using var lab=new DataFileWorkspace(root);
        var ready=lab.StartLocal("self",path,true);var calls=new List<string>();LocalDataFileRequest? request=null;
        var opening=new LocalFileOpenView{Ticket="fixture-open",State="Completed",Name=ready.Name,BytesProcessed=ready.TotalBytes,TotalBytes=ready.TotalBytes,Encoding=ready.HeaderEncoding,Message="标准UTF-8文件已就绪。",Result=ready};
        baseUrl="http://127.0.0.1/";mockProxyFlow.Checked=false;contractApi=(route,body)=>{calls.Add(route);if(route=="/local-file-open"){request=(LocalDataFileRequest)body!;return opening;}if(route=="/local-file-open/"+opening.Ticket)return opening;if(route=="/files/current")return ready;if(route.Contains("/rows?"))return new DataFilePage();throw new InvalidOperationException(route);};
        try
        {
            var accepted=HandleDroppedFilesAsync(new DataObject(DataFormats.FileDrop,new[]{path})).GetAwaiter().GetResult();var recognition=dataFileInfo.Text;
            var rejects=new List<object>();
            foreach(var bad in new[]{new[]{path,path},new[]{Path.ChangeExtension(path,".zip")},new[]{Path.GetDirectoryName(path)!}})
            {
                var ok=HandleDroppedFilesAsync(new DataObject(DataFormats.FileDrop,bad)).GetAwaiter().GetResult();var before=calls.Count;StartDataSimulationAsync().GetAwaiter().GetResult();rejects.Add(new{rejected=!ok,blocksStart=fileInputFailed&&calls.Count==before,message=dataFileInfo.Text});
            }
            var recovered=HandleDroppedFilesAsync(new DataObject(DataFormats.FileDrop,new[]{path})).GetAwaiter().GetResult();
            return new{dropAccepted=accepted,recoveredAfterInvalid=recovered&&!fileInputFailed,prepareOnly=request?.PrepareOnly==true,registeredPath=request?.Path,recognition,headerEncoding=ready.HeaderEncoding,detectedRecordFormat=ready.DetectedRecordFormat,fileBytes=ready.TotalBytes,conversionProgressVisible=fileOpenProgress.Visible,openProtocol=calls.Contains("/local-file-open"),wholeWindowDrop=fileDropTargets.Contains(this),gridDrop=fileDropTargets.Contains(grid),apiBoxDrop=fileDropTargets.Contains(sourceUrl),dropTargetCount=fileDropTargets.Count,rejections=rejects,paths=calls,backendNetworkStarted=false,windowShown=false};
        }
        finally{contractApi=null;baseUrl="";}
    }
}
