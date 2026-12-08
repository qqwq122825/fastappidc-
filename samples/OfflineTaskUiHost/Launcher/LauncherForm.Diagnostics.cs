using System.Diagnostics;
using System.Drawing;
using System.Net.Http.Json;
using System.Windows.Forms;
using Node.Contracts;
namespace Node.Host;
internal sealed partial class LauncherForm
{
    private readonly Button stallSampleButton=new(){Text="定向采样（单次）",AutoSize=true};
    private readonly Label stallSampleResult=new(){Text="单次请求追踪＋队头阶段/预算；不含账号密码。",AutoSize=true,MaximumSize=new Size(278,0),ForeColor=Color.DimGray};
    private readonly CancellationTokenSource stallCaptureStop=new();
    private long uiHeartbeat=Stopwatch.GetTimestamp();
    private bool stallCaptureBusy;
    private async Task CaptureStallAsync()
    {
        if(stallCaptureBusy)return;
        stallCaptureBusy=true;stallSampleButton.Enabled=false;stallSampleResult.Text="已启动单次追踪；超时后仍有界等待服务端记录，请保持任务运行…";
        var expectedUrl=baseUrl;var key=adminKey;var id=currentDataFile?.Id??"";var expectedPid=Environment.ProcessId;
        var path=Path.Combine(AppContext.BaseDirectory,"data","diagnostics","stall-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N")+".jsonl");
        try
        {
            var result=await Task.Run(async()=>
            {
                var configuredData=Environment.GetEnvironmentVariable("NODE_DATA_DIR");var diagnosticDirectory=string.IsNullOrWhiteSpace(configuredData)?Path.GetDirectoryName(path)!:Path.Combine(configuredData,"diagnostics");
                try{StallSidebandWriter.Request(diagnosticDirectory,expectedPid,id);}catch(Exception failure)when(failure is IOException or UnauthorizedAccessException){/* HTTP sampling still works */}
                using var client=new HttpClient(new SocketsHttpHandler{UseProxy=false}){Timeout=Timeout.InfiniteTimeSpan};
                async Task<StallBackendSnapshot> Probe(string requestId,CancellationToken token)
                {
                    if(string.IsNullOrEmpty(expectedUrl))throw new HttpRequestException();
                    using var request=new HttpRequestMessage(HttpMethod.Get,expectedUrl.TrimEnd('/')+"/diagnostics/stall?id="+Uri.EscapeDataString(id));
                    request.Headers.Add("X-Stall-Probe",requestId);request.Headers.Add("X-Node-Token",key);request.Headers.Add("X-Node-Client","native");
                    using var response=await client.SendAsync(request,token);response.EnsureSuccessStatusCode();
                    return await response.Content.ReadFromJsonAsync<StallBackendSnapshot>(cancellationToken:token)??throw new InvalidDataException();
                }
                return await StallDiagnosticCapture.CaptureAsync(path,ct=>Probe("",ct),()=>Interlocked.Read(ref uiHeartbeat),samples:1,token:stallCaptureStop.Token,sideband:()=>StallSidebandWriter.Read(diagnosticDirectory,expectedPid,id),correlatedProbe:Probe);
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
