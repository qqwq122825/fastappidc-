using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
namespace Node.Host;

internal sealed partial class LauncherForm
{
    private bool closingUiActive;
    private Panel? closingOverlay;
    private ClosingSpinner? closingSpinner;
    private System.Windows.Forms.Timer? closingSpinnerTimer;
    private readonly Dictionary<Control,bool> closingControlStates=[];
    private void BeginClosingUi()
    {
        if(closingUiActive)return;
        closingUiActive=true;activityTimer.Stop();
        foreach(Control control in Controls){closingControlStates[control]=control.Enabled;control.Enabled=false;}
        var overlay=new Panel{Dock=DockStyle.Fill,BackColor=Color.FromArgb(245,247,251),TabStop=true};
        var body=new TableLayoutPanel{Size=new Size(440,150),ColumnCount=2,RowCount=2,BackColor=overlay.BackColor};
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,76));body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        body.RowStyles.Add(new RowStyle(SizeType.Absolute,44));body.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        var spinner=new ClosingSpinner{Size=new Size(52,52),Anchor=AnchorStyles.Top,Margin=new Padding(8,12,8,0)};
        var title=new Label{Text="正在关闭中，请稍候…",AutoSize=true,Anchor=AnchorStyles.Left,ForeColor=Color.DarkSlateBlue};
        var detail=new Label{AutoSize=true,MaximumSize=new Size(350,0),ForeColor=Color.DimGray,Text="正在等待后台退出…"};
        body.Controls.Add(spinner,0,0);body.SetRowSpan(spinner,2);body.Controls.Add(title,1,0);body.Controls.Add(detail,1,1);
        overlay.Controls.Add(body);
        void Center()=>body.Location=new Point(Math.Max(0,(overlay.ClientSize.Width-body.Width)/2),Math.Max(0,(overlay.ClientSize.Height-body.Height)/2));
        overlay.SizeChanged+=(_,_)=>Center();closingOverlay=overlay;closingSpinner=spinner;
        Controls.Add(overlay);overlay.BringToFront();Center();overlay.Focus();
        var clock=Stopwatch.StartNew();var lastSecond=-1;
        closingSpinnerTimer=new System.Windows.Forms.Timer{Interval=80};
        closingSpinnerTimer.Tick+=(_,_)=>
        {
            if(!closingUiActive)return;
            spinner.Angle=(spinner.Angle+24)%360;spinner.Invalidate();
            var seconds=(int)clock.Elapsed.TotalSeconds;if(seconds==lastSecond)return;lastSecond=seconds;
            detail.Text="正在通知后台停止并等待退出。\n"+
                (shutdownSettings.ForceKillOnClose?$"总等待 {shutdownSettings.GraceWaitSeconds} 秒，超时将强杀本窗口启动的后台。":"超时强杀已关闭；未退出时会保留窗口。")+
                $"\n已等待 {seconds} 秒";
        };
        closingSpinnerTimer.Start();overlay.Refresh();
    }
    private void EndClosingUi(bool restoreControls=true)
    {
        closingUiActive=false;closingSpinnerTimer?.Stop();closingSpinnerTimer?.Dispose();closingSpinnerTimer=null;closingSpinner=null;
        if(closingOverlay is {} overlay)
        {
            void ForgetDropTargets(Control control){foreach(Control child in control.Controls)ForgetDropTargets(child);fileDropTargets.Remove(control);}
            ForgetDropTargets(overlay);Controls.Remove(overlay);overlay.Dispose();closingOverlay=null;
        }
        if(restoreControls)foreach(var item in closingControlStates)if(!item.Key.IsDisposed)item.Key.Enabled=item.Value;
        closingControlStates.Clear();if(restoreControls)UpdateButtons();
    }
    private sealed class ClosingSpinner : Control
    {
        internal int Angle;
        internal ClosingSpinner()=>SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            var area=new RectangleF(5,5,Math.Max(1,Width-10),Math.Max(1,Height-10));
            using var track=new Pen(Color.FromArgb(220,226,235),4);using var arc=new Pen(Color.SteelBlue,4){StartCap=LineCap.Round,EndCap=LineCap.Round};
            e.Graphics.DrawEllipse(track,area);e.Graphics.DrawArc(arc,area,Angle,265);
        }
    }
}
