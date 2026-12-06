using System.Drawing;
using System.Net.Http;
using System.Windows.Forms;
using Node.Contracts;
namespace Node.Host;
internal sealed partial class LauncherForm
{
    private readonly Button proxyConnectivity=new(){Text="测试代理（拉取1个 SOCKS5 → Google）",AutoSize=true,MinimumSize=new Size(0,36)};
    private readonly Label proxyConnectivityResult=new(){AutoSize=true,MaximumSize=new Size(278,0),ForeColor=Color.DimGray,Text="点击后：拉取1个 SOCKS5 → 访问 Google → 查询出口IP；不启动账号校验。"};
    private bool connectivityBusy;
    private void ShowProxyConnectivity(ProxyConnectivityResult result)
    {
        proxyConnectivityResult.Text=$"入口：{result.ProxyAddress}\n"+string.Join("\n",result.Steps.Select(step=>$"{step.Stage}：{step.Outcome} · {step.DurationMs:0}ms · {step.Detail}"))+"\n"+result.Message;
        proxyConnectivityResult.ForeColor=result.Outcome=="Success"?Color.DarkGreen:Color.Firebrick;
    }
    public object ProxyConnectivityUiContract(string? screenshot=null)
    {
        contractPreview=true;status.Text="连接测试界面预览 · "+HealthInfo.CurrentBuild;
        ShowDevicePool(new(){TotalDevices=17,IdleDevices=17});
        ShowProxyConnectivity(new(){Outcome="Success",ProxyAddress="192.0.2.12:1080",GoogleStatus=200,GoogleOutcome="Success",ExitIp="203.0.113.12",ExitOutcome="Success",Message="合成夹具：不含真实代理/账号数据。",Steps=[new("提取1个代理","Imported",10,"1条"),new("Google","Success",20,"HTTP 200"),new("出口IP","Success",20,"203.0.113.12")]});
        Show();Application.DoEvents();
        if(screenshot is not null){using var bitmap=new Bitmap(Width,Height);DrawToBitmap(bitmap,new Rectangle(Point.Empty,Size));bitmap.Save(screenshot);}
        return new{button=proxyConnectivity.Text,visible=proxyConnectivity.Visible,result=proxyConnectivityResult.Text,build=HealthInfo.CurrentBuild};
    }
    private async Task TestProxyConnectivityAsync()
    {
        if(connectivityBusy||string.IsNullOrEmpty(baseUrl)||currentDataFile?.State=="Running")return;
        connectivityBusy=true;UpdateButtons();proxyConnectivityResult.Text="正在提取1个代理并测试Google和出口IP…";
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(150));
        try
        {
            var result=await ApiAsync<ProxyConnectivityResult>("/proxy-api/connectivity",HttpMethod.Post,CurrentSettings(),deadline.Token);
            if(result is null||IsDisposed)return;
            ShowProxyConnectivity(result);
        }
        catch(Exception error){if(!IsDisposed){proxyConnectivityResult.Text="连接测试未完成："+(error is OperationCanceledException?"已超时/取消。":error.Message);proxyConnectivityResult.ForeColor=Color.Firebrick;}}
        finally{connectivityBusy=false;UpdateButtons();}
    }
}
