using System.Drawing;
using System.Windows.Forms;
using OfflineTaskUiHost;

namespace Node.Host;

internal sealed partial class LauncherForm
{
    private readonly Label networkSpeed = new()
    {
        AutoSize = true, ForeColor = Color.SlateGray,
        Text = "本 EXE · 上传 ↑ — · 下载 ↓ —",
        AccessibleName = "当前 EXE 上传和下载网速"
    };
    private readonly ProcessNetworkSpeed processNetworkSpeed = new();
    private readonly System.Windows.Forms.Timer networkSpeedTimer = new() { Interval = 1000 };
    private readonly ToolTip networkSpeedTip = new();

    private void InitializeNetworkSpeed()
    {
        networkSpeedTip.SetToolTip(networkSpeed,
            "当前 .NET 进程的 Socket 收发速率，每秒采样；含本机回环和网页流量。" +
            "不含其他进程、原生网络库、IP/TCP 包头或重传。首次采样或超过 3.5 秒未更新显示 —。");
        // Independent of async task/status polling: no new request, no async-void reentry.
        networkSpeedTimer.Tick += (_, _) =>
        {
            if (!IsDisposed && !Disposing) networkSpeed.Text = processNetworkSpeed.DisplayText();
        };
        networkSpeedTimer.Start();
        FormClosed += (_, _) =>
        {
            networkSpeedTimer.Stop();
            networkSpeedTimer.Dispose();
            processNetworkSpeed.Dispose();
            networkSpeedTip.Dispose();
        };
    }
}
