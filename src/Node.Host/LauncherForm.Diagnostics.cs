using System.Diagnostics;
using System.Drawing;
using System.Net.Http.Json;
using System.Windows.Forms;
using Node.Contracts;
namespace Node.Host;
internal sealed partial class LauncherForm
{
    private readonly Button stallSampleButton=new(){Text="卡顿采样（10～15秒）",AutoSize=true};
    private readonly Label stallSampleResult=new(){Text="卡顿时采样；仅记录计数与阶段，不含账号密码。",AutoSize=true,MaximumSize=new Size(278,0),ForeColor=Color.DimGray};
    private readonly CancellationTokenSource stallCaptureStop=new();
    private long uiHeartbeat=Stopwatch.GetTimestamp();
    private bool stallCaptureBusy;
    private async Task CaptureStallAsync()
    {
        if(stallCaptureBusy)return;
        stallCaptureBusy=true;stallSampleButton.Enabled=false;stallSampleResult.Text="正在采样，请保持当前任务运行…";
        var expectedUrl=baseUrl;var key=adminKey;var id=currentDataFile?.Id??"";var expectedPid=child?.Id??0;
        var path=Path.Combine(AppContext.BaseDirectory,"data","diagnostics","stall-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N")+".jsonl");
        try
        {
            var result=await Task.Run(async()=>
            {
                var configuredData=Environment.GetEnvironmentVariable("NODE_DATA_DIR");var diagnosticDirectory=string.IsNullOrWhiteSpace(configuredData)?Path.GetDirectoryName(path)!:Path.Combine(configuredData,"diagnostics");
                try{StallSidebandWriter.Request(diagnosticDirectory,expectedPid,id);}catch(Exception failure)when(failure is IOException or UnauthorizedAccessException){/* HTTP sampling still works */}
                using var client=new HttpClient(new SocketsHttpHandler{UseProxy=false}){Timeout=Timeout.InfiniteTimeSpan};
                async Task<StallBackendSnapshot> Probe(CancellationToken token)
                {
                    if(string.IsNullOrEmpty(expectedUrl))throw new HttpRequestException();
                    using var request=new HttpRequestMessage(HttpMethod.Get,expectedUrl.TrimEnd('/')+"/diagnostics/stall?id="+Uri.EscapeDataString(id));
                    request.Headers.Add("X-Node-Token",key);request.Headers.Add("X-Node-Client","native");
                    using var response=await client.SendAsync(request,token);response.EnsureSuccessStatusCode();
                    return await response.Content.ReadFromJsonAsync<StallBackendSnapshot>(cancellationToken:token)??throw new InvalidDataException();
                }
                return await StallDiagnosticCapture.CaptureAsync(path,Probe,()=>Interlocked.Read(ref uiHeartbeat),token:stallCaptureStop.Token,sideband:()=>StallSidebandWriter.Read(diagnosticDirectory,expectedPid,id));
            });
            if(IsDisposed||Disposing)return;
            stallSampleResult.Text=$"已采集{result.Samples}点；线索{result.Signals.Length}项（不等于根因）。文件：{result.Path}";
        }
        catch(Exception error)
        {
            if(!IsDisposed&&!Disposing)stallSampleResult.Text="采样未完成（"+error.GetType().Name+"）；请检查data/diagnostics目录权限或磁盘空间。";
        }
        finally{stallCaptureBusy=false;if(!IsDisposed&&!Disposing)stallSampleButton.Enabled=true;}
    }
}
