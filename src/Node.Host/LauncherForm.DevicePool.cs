using System.Drawing;
using System.Windows.Forms;
using Node.Contracts;

namespace Node.Host;
internal sealed partial class LauncherForm
{
    private readonly Label devicePoolStatus=new(){AutoSize=false,Dock=DockStyle.Fill,ForeColor=Color.DarkSlateBlue,Text="当前设备池：正在读取本地缓存…"};
    private DevicePoolStatus? lastDevicePool;
    private bool devicePoolPolling;
    private void ShowDevicePool(DevicePoolStatus view)
    {
        lastDevicePool=view;var needed=Math.Max(0,(int)mockConcurrency.Value-view.TotalDevices);
        devicePoolStatus.Text=$"当前设备池 {view.TotalDevices:N0} 个 · 空闲 {view.IdleDevices:N0} · 占用 {view.LeasedDevices:N0} · 注册中 {view.RegisteringDevices:N0} · 取公共头中 {view.PreparingHeaders:N0} \n等待注册 {view.WaitingRegistration:N0} · 等待取头 {view.WaitingHeaders:N0} · 待新增 {needed:N0} · 待删除 {view.PendingDeletion:N0} · 清理失败 {view.CleanupFailures:N0}";
    }
    private async Task PollDevicePoolAsync()
    {
        if(devicePoolPolling||string.IsNullOrEmpty(baseUrl)||IsDisposed)return;devicePoolPolling=true;
        try{var view=await ApiAsync<DevicePoolStatus>("/devices/pool");if(view is not null&&!IsDisposed)ShowDevicePool(view);}
        catch{if(!IsDisposed)devicePoolStatus.Text="当前设备池：读取失败（不是0个），等待重试。";}
        finally{devicePoolPolling=false;}
    }
    public object DevicePoolUiContract(DevicePoolStatus view,string? screenshot=null,int concurrency=20)
    {
        contractPreview=true;mockConcurrency.Value=Math.Clamp(concurrency,1,8192);ShowDevicePool(view);Show();Application.DoEvents();
        if(screenshot is not null){using var bitmap=new Bitmap(Width,Height);DrawToBitmap(bitmap,new Rectangle(Point.Empty,Size));bitmap.Save(screenshot);}
        return new{text=devicePoolStatus.Text,visible=devicePoolStatus.Visible,total=view.TotalDevices,registering=view.RegisteringDevices,headers=view.PreparingHeaders};
    }
}
