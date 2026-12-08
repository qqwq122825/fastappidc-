using Node.Contracts;
namespace Node.Host;
// No WinForms dependency: the native stale/unknown display contract is tested offline.
internal static class DevicePoolStatusText
{
    internal static string Format(DevicePoolStatus? view,int concurrency,double localAgeMs=0,bool requestFailed=false)
    {
        if(view is null||view.HasSnapshot is false)
            return view?.SnapshotErrorKind.Length>0||requestFailed?"当前设备池：状态暂未取得（不是0个），等待刷新。":"当前设备池：正在初始化（尚无有效快照）。";
        var needed=Math.Max(0,concurrency-view.TotalDevices);var age=Math.Max(0,(view.SnapshotAgeMs??0)+localAgeMs);
        var text=$"当前设备池 {view.TotalDevices:N0} 个 · 空闲 {view.IdleDevices:N0} · 占用 {view.LeasedDevices:N0} · 注册中 {view.RegisteringDevices:N0} · 取公共头中 {view.PreparingHeaders:N0} \n等待注册 {view.WaitingRegistration:N0} · 等待取头 {view.WaitingHeaders:N0} · 待新增 {needed:N0} · 待删除 {view.PendingDeletion:N0} · 清理失败 {view.CleanupFailures:N0}";
        var condition=requestFailed?"刷新失败，保留上次状态":view.SnapshotErrorKind.Length>0?"后台刷新失败，保留上次状态":view.SnapshotStale||age>=3000?"后台刷新延迟，保留上次状态":"状态已更新";
        return text+$"\n{condition} · 快照 {age/1000:F1} 秒前";
    }
}
