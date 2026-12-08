using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using Node.Contracts;

namespace Node.Host;
internal sealed partial class LauncherForm
{
    private readonly Dictionary<string,Label> metricLabels=new(),metricTitles=new();
    private readonly Dictionary<string,Control> metricCells=new();
    private readonly ToolTip metricCountTips=new();
    private readonly NumericUpDown retryCount=new(){Minimum=0,Maximum=5,Value=0,Dock=DockStyle.Fill};
    private readonly NumericUpDown timeoutSeconds=new(){Minimum=1,Maximum=60,Value=15,Dock=DockStyle.Fill};
    private readonly ProgressBar runProgress=new(){Dock=DockStyle.Fill,Maximum=1000,Height=9};
    private readonly Label progressCaption=new(){AutoSize=true,Text="请选择数据文件",ForeColor=Color.SlateGray};
    private readonly Label hourlyRateCaption=new(){AutoSize=true,Text="— 条/小时 · 预计剩余 未开始",ForeColor=Color.SlateGray};
    private readonly Label stageCaption=new(){AutoSize=true,Text="尚未开始验证",ForeColor=Color.SlateGray};
    private readonly Button pauseTask=new(){Text="暂停",AutoSize=true};
    private readonly Button cancelBatch=new(){Text="终止任务",AutoSize=true,Enabled=false},refreshBatch=new(){Text="刷新状态",AutoSize=true};
    private readonly TextBox searchResults=new(); // Unmounted legacy field; never displayed.
    private readonly ComboBox resultFilter=new(){Width=155,DropDownStyle=ComboBoxStyle.DropDownList};
    private readonly ComboBox resultsView=new(); // Unmounted; data is the sole view.
    private readonly Button exportResults=new(){Text="导出",AutoSize=true,Enabled=false},previousPage=new(){Text="上一页",AutoSize=true},nextPage=new(){Text="下一页",AutoSize=true};
    private readonly Label pageCaption=new(){AutoSize=true,Text="第1页 · 每页100行",Padding=new Padding(5,7,5,0)};
    private bool dataResultsView=true;
    private RunSnapshot? dashboardSnapshot;
    private const int ResultPageSize=100;
    private static readonly string[] MetricKeys=["total","completed","remaining","rate","googleOk","googleFail","exitOk","exitFail","timeout","cancelled","extra1","extra2"];
    private static readonly string[] DataTitles=["总数","完成","剩余","速度","密码正确","密码错误","未激活","锁定","双重验证","不存在","超时","其他"];
    private static string LocalBuild
    {
        get
        {
            var assembly = System.Reflection.Assembly.GetEntryAssembly() ?? typeof(LauncherForm).Assembly;
            var version = assembly.GetCustomAttribute<System.Reflection.AssemblyFileVersionAttribute>()?.Version ?? "1.0.0";
            var buildDate = assembly.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>()
                .FirstOrDefault(m => m.Key == "BuildDateUtc8")?.Value ?? "";
            var info = assembly.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            var at = info.IndexOf('+');
            var commit = at >= 0 && info.Length - at >= 8 ? info[(at + 1)..][..7] : "";
            return $"v{version}" + (buildDate.Length > 0 ? " · " + buildDate : "") + (commit.Length > 0 ? " · " + commit : "");
        }
    }

    private void BuildDashboardLayout()
    {
        Text=$"数据校验 · {LocalBuild}";ClientSize=new Size(1480,880);MinimumSize=new Size(1160,740);StartPosition=FormStartPosition.CenterScreen;BackColor=Color.FromArgb(245,247,251);Font=new Font("Microsoft YaHei UI",9F);AutoScaleMode=AutoScaleMode.Dpi;
        var outer=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Padding=new Padding(12)};outer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));outer.RowStyles.Add(new RowStyle(SizeType.Absolute,50));outer.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        var top=new FlowLayoutPanel{Dock=DockStyle.Fill,BackColor=Color.White,Padding=new Padding(12,5,12,4),FlowDirection=FlowDirection.RightToLeft};top.Controls.Add(historyButton);top.Controls.Add(clearDataButton);top.Controls.Add(openConsole);historyButton.Click+=(_,_)=>OpenHistoryWindow();clearDataButton.Click+=async(_,_)=>await ClearDataAsync();top.Controls.Add(settingsButton);top.Controls.Add(updateButton);top.Controls.Add(status);outer.Controls.Add(top,0,0);
        var split=new SplitContainer{Dock=DockStyle.Fill,Size=new Size(1450,800),SplitterDistance=326,SplitterWidth=14,Panel1MinSize=310,Panel2MinSize=780,FixedPanel=FixedPanel.Panel1};
        var left=new TableLayoutPanel{Dock=DockStyle.Top,AutoSize=true,ColumnCount=1,Padding=new Padding(17),BackColor=Color.White};left.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        void Add(Control c,int margin=12){var row=left.RowCount++;left.RowStyles.Add(new RowStyle(SizeType.AutoSize));c.Margin=new Padding(0,margin,0,0);c.Anchor=AnchorStyles.Left|AnchorStyles.Right|AnchorStyles.Top;left.Controls.Add(c,0,row);}
        Add(new Label{Text="任务设置",AutoSize=true,Font=new Font(Font,FontStyle.Bold)},0);Add(new Label{Text="代理 API",AutoSize=true},16);Add(sourceUrl,5);saveButton.Text="保存接口";Add(saveButton,6);Add(settingsResult,6);Add(proxyConnectivity,6);Add(proxyConnectivityResult,5);proxyConnectivity.Click+=async(_,_)=>await TestProxyConnectivityAsync();AddFileInput(Add);
        var actions=new FlowLayoutPanel{AutoSize=true,WrapContents=true};testButton.Text="开始验证";foreach(var b in new[]{testButton,pauseTask,cancelBatch}){b.MinimumSize=new Size(85,36);actions.Controls.Add(b);}Add(actions,18);Add(operationResult,10);Add(stallSampleButton,10);Add(stallSampleResult,5);stallSampleButton.Click+=async(_,_)=>await CaptureStallAsync();split.Panel1.AutoScroll=true;split.Panel1.Controls.Add(left);
        var right=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=2};right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));right.RowStyles.Add(new RowStyle(SizeType.Absolute,400));right.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        var progress=new TableLayoutPanel{Dock=DockStyle.Fill,BackColor=Color.White,Padding=new Padding(15),ColumnCount=1,RowCount=8};progress.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));foreach(var h in new[]{26,0,210,10,25,25,30,25})progress.RowStyles.Add(new RowStyle(SizeType.Absolute,h));progress.Controls.Add(new Label{Text="进度与结果",AutoSize=true,Font=new Font(Font,FontStyle.Bold)},0,0);
        var metrics=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=4,RowCount=3};for(var i=0;i<4;i++)metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,25));for(var i=0;i<3;i++)metrics.RowStyles.Add(new RowStyle(SizeType.Percent,100f/3));
        for(var i=0;i<MetricKeys.Length;i++){var cell=new Panel{Dock=DockStyle.Fill,Padding=new Padding(6),Visible=true};var title=new Label{Text=DataTitles[i],Dock=DockStyle.Top,Height=18,ForeColor=Color.SlateGray};var value=new Label{Text=i==3?"—":"0",Dock=DockStyle.Bottom,Height=32,Font=new Font("Segoe UI",18F,FontStyle.Bold)};cell.Controls.Add(title);cell.Controls.Add(value);metricTitles[MetricKeys[i]]=title;metricLabels[MetricKeys[i]]=value;metricCells[MetricKeys[i]]=cell;metrics.Controls.Add(cell,i%4,i/4);}
        progress.Controls.Add(devicePoolStatus,0,1);progress.Controls.Add(metrics,0,2);progress.Controls.Add(runProgress,0,3);progress.Controls.Add(progressCaption,0,4);progress.Controls.Add(activity,0,5);progress.Controls.Add(stageCaption,0,6);progress.Controls.Add(hourlyRateCaption,0,7);right.Controls.Add(progress,0,0);
        var results=new TableLayoutPanel{Dock=DockStyle.Fill,BackColor=Color.White,Padding=new Padding(14),ColumnCount=1,RowCount=3,Margin=new Padding(0,10,0,0)};results.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));results.RowStyles.Add(new RowStyle(SizeType.Absolute,40));results.RowStyles.Add(new RowStyle(SizeType.Percent,100));results.RowStyles.Add(new RowStyle(SizeType.Absolute,40));var toolbar=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft};toolbar.Controls.Add(exportResults);toolbar.Controls.Add(resultFilter);toolbar.Controls.Add(searchResultEmail);toolbar.Controls.Add(resultEmail);tableTitle.Text="当前任务结果";tableTitle.Margin=new Padding(0,7,16,0);toolbar.Controls.Add(tableTitle);results.Controls.Add(toolbar,0,0);ConfigureResultColumns(true);results.Controls.Add(grid,0,1);var pager=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.RightToLeft,WrapContents=false};pager.Controls.Add(nextPage);pager.Controls.Add(pageCaption);pager.Controls.Add(previousPage);results.Controls.Add(pager,0,2);right.Controls.Add(results,0,1);split.Panel2.Controls.Add(right);outer.Controls.Add(split,0,1);Controls.Add(outer);
        resultFilter.Items.AddRange(["全部行","密码正确","密码错误","未激活","锁定","双重验证","不存在","超时","其他"]);resultFilter.SelectedIndex=0;
        resultFilter.SelectedIndexChanged+=async(_,_)=>{dataPage=1;fileRowsStamp="";ShowCachedCategory();await PollDataFileAsync();};previousPage.Click+=async(_,_)=>{dataPage=Math.Max(1,dataPage-1);fileRowsStamp="";await PollDataFileAsync();};nextPage.Click+=async(_,_)=>{dataPage++;fileRowsStamp="";await PollDataFileAsync();};exportResults.Click+=async(_,_)=>await ExportDataFileAsync();refreshBatch.Click+=async(_,_)=>{await PollActivityAsync();await PollDataFileAsync();};
        pauseTask.Click+=async(_,_)=>{if(currentDataFile is not {State:"Running"})return;try{currentDataFile=await ApiAsync<DataFileView>("/files/"+currentDataFile.Id+(currentDataFile.Paused?"/resume":"/pause"),System.Net.Http.HttpMethod.Post);await PollDataFileAsync();UpdateButtons();}catch{operationResult.Text="暂停/继续未确认，请刷新。";}};
        cancelBatch.Click+=async(_,_)=>await CancelCurrentOperationAsync();
        WireFileDropTargets(this);
    }
    // Legacy backend snapshots are retained for protocol compatibility, not displayed in this data-only UI.
    private void ApplyDashboardSnapshot(RunSnapshot? snapshot){dashboardSnapshot=snapshot;}
    private void FilterDashboardRows(){}
    private void ExportDashboardResults(){}
}
