using Node.Contracts;
namespace Node.Host;
internal static class TaskRateText
{
    internal static string Format(DataFileView view)
    {
        if(!view.ValidationStarted)return "— 条/小时 · 预计剩余 未开始";
        var hourly=double.IsFinite(view.RowsPerSecond)?(long)Math.Clamp(Math.Round(view.RowsPerSecond*3600d),0,9e15):0;
        return DashboardNumbers.Count(hourly)+"条/小时 · 预计剩余 "+Remaining(view);
    }
    private static string Remaining(DataFileView view)
    {
        if(view.State!="Running")return view.State=="Completed"?"已完成":view.State=="Cancelled"?"已停止":"已结束";
        if(view.Stopping)return "收尾中";if(view.Paused)return "暂停中";if(view.TotalRows<=0)return "统计中";
        var left=Math.Max(0,view.TotalRows-Math.Max(view.RowsCommitted,view.RowsFinished));
        if(left==0)return view.RowsCommitted<view.TotalRows?"等待入库":"收尾中";
        if(!double.IsFinite(view.RowsPerSecond)||view.RowsPerSecond<=0)return "计算中";
        var seconds=(long)Math.Clamp(Math.Ceiling(left/view.RowsPerSecond),0,3599999999d);
        return $"{seconds/3600:00}:{seconds/60%60:00}:{seconds%60:00}";
    }
}
