using System.Drawing;
using System.Windows.Forms;
using Node.Contracts;
namespace Node.Host;
internal sealed partial class LauncherForm
{
    internal object DeviceUiContract(string? screenshot)
    {
        var result=DataTaskContract();
        if(screenshot is not null)
        {
            currentDataFile=new(){Id="device-ui-fixture",Name="1.txt",Source="LocalOriginal",State="Running",Mode="LocalMock_AccountPassword_NoNetwork",Concurrency=200,UseDevicePool=true,DeviceMaxUses=100,DeviceLeased=200,TotalBytes=43008,RowsRead=42,RowsCommitted=6,BytesRead=6144,RowsPerSecond=5,Counts=new(){["PasswordCorrect"]=6}};
            mockConcurrency.Value=200;deviceMaxUses.Value=100;dataFileInfo.Text=DescribeInput(currentDataFile);ApplyFileSummary(currentDataFile);grid.Rows.Clear();grid.Rows.Add(FileCells(new DataFileRow{LineNumber=6,Account="fixture",Password="MockOnly",Status="PasswordCorrect",DeviceId="baseid-0123456789abcdef0123456789abcdef",DeviceUsed=6,DeviceMaxUses=100,HttpStatus=200,HttpIsSimulated=true,BusinessCode="MOCK_PASSWORD_CORRECT",Reason="密码正确（模拟）"}));operationResult.Text="验证中";
            contractPreview=true;Opacity=0;ShowInTaskbar=false;Show();activityTimer.Stop();Application.DoEvents();PerformLayout();using var bitmap=new Bitmap(Width,Height);DrawToBitmap(bitmap,new Rectangle(0,0,Width,Height));bitmap.Save(screenshot,System.Drawing.Imaging.ImageFormat.Png);Hide();
        }
        return result;
    }
}
