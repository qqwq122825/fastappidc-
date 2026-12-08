using System.Drawing;
using System.Windows.Forms;
using Node.Contracts;

namespace Node.Host;
internal sealed partial class LauncherForm
{
    private readonly Label devicePoolStatus=new(){AutoSize=false,Visible=false,Dock=DockStyle.Fill,ForeColor=Color.DarkSlateBlue,Text="当前设备池：等待内存快照…"};
    private DevicePoolStatus? lastDevicePool;
    private bool devicePoolPolling;private long lastDevicePoolAt;
    private void ShowDevicePool(DevicePoolStatus view)
    {
        lastDevicePool=view;lastDevicePoolAt=System.Diagnostics.Stopwatch.GetTimestamp();
        devicePoolStatus.Text=DevicePoolStatusText.Format(view,(int)mockConcurrency.Value);
    }
    private async Task PollDevicePoolAsync()
    {
        if(!devicePoolStatus.Visible||devicePoolPolling||string.IsNullOrEmpty(baseUrl)||IsDisposed)return;devicePoolPolling=true;
        var expectedUrl=baseUrl;var expectedPid=Environment.ProcessId;
        try
        {
            using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var view=await ApiAsync<DevicePoolStatus>("/devices/pool",token:budget.Token);
            if(view is not null&&!IsDisposed&&baseUrl==expectedUrl&&(Environment.ProcessId)==expectedPid)ShowDevicePool(view);
        }
        catch
        {
            if(!IsDisposed&&baseUrl==expectedUrl&&(Environment.ProcessId)==expectedPid)
                devicePoolStatus.Text=DevicePoolStatusText.Format(lastDevicePool,(int)mockConcurrency.Value,lastDevicePoolAt==0?0:System.Diagnostics.Stopwatch.GetElapsedTime(lastDevicePoolAt).TotalMilliseconds,requestFailed:true);
        }
        finally{devicePoolPolling=false;}
    }
    public object DevicePoolUiContract(DevicePoolStatus view,string? screenshot=null,int concurrency=20)
    {
        contractPreview=true;mockConcurrency.Value=Math.Clamp(concurrency,1,8192);ShowDevicePool(view);Show();Application.DoEvents();
        if(screenshot is not null){using var bitmap=new Bitmap(Width,Height);DrawToBitmap(bitmap,new Rectangle(Point.Empty,Size));bitmap.Save(screenshot);}
        return new{text=devicePoolStatus.Text,visible=devicePoolStatus.Visible,total=view.TotalDevices,registering=view.RegisteringDevices,headers=view.PreparingHeaders};
    }
}
