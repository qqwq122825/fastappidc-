using System.Drawing;
using System.Net.Http;
using System.Windows.Forms;
using Node.Contracts;
namespace Node.Host;
internal sealed partial class LauncherForm
{
    private HistoryResultsForm? historyWindow;
    private void OpenHistoryWindow()
    {
        if(historyWindow is {IsDisposed:false}){historyWindow.Activate();return;}
        historyWindow=new(this);historyWindow.Show(this);
    }
    private sealed class HistoryResultsForm:Form
    {
        private readonly LauncherForm host;
        private readonly ComboBox list=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=650};
        private readonly TextBox email=new(){Width=240,PlaceholderText="完整邮箱精确查询（最多100条）",MaxLength=254};
        private readonly Button search=new(){Text="查询 / 清空恢复预览",AutoSize=true};
        private string query="";
        private readonly ComboBox category=new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=155};
        private readonly DataGridView rows=new(){Dock=DockStyle.Fill,ReadOnly=true,AllowUserToAddRows=false,RowHeadersVisible=false,AutoSizeColumnsMode=DataGridViewAutoSizeColumnsMode.Fill};
        private readonly Label summary=new(){Dock=DockStyle.Fill,AutoSize=false,Padding=new Padding(8),Text="请选择历史任务，点击查看；不支持重新校验。"};
        private readonly Label pageInfo=new(){AutoSize=true,Padding=new Padding(8)};
        private readonly Button view=new(){Text="查看",AutoSize=true},delete=new(){Text="删除",AutoSize=true,ForeColor=Color.Firebrick},newer=new(){Text="较新",AutoSize=true},older=new(){Text="更早",AutoSize=true},previous=new(){Text="上一页",AutoSize=true},next=new(){Text="下一页",AutoSize=true},export=new(){Text="导出TXT",AutoSize=true,Enabled=false};
        private readonly Button details=new(){Text="导出业务详情TXT",AutoSize=true};
        private List<TaskHistoryItem> items=[];private DataFileView? selected;private int offset;private long page=1;private bool loading;
        public HistoryResultsForm(LauncherForm host)
        {
            this.host=host;Text="历史任务 · 只读结果";ClientSize=new(1250,760);MinimumSize=new(1000,650);StartPosition=FormStartPosition.CenterParent;Font=host.Font;
            var layout=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,Padding=new Padding(12)};foreach(var height in new[]{50,110})layout.RowStyles.Add(new(SizeType.Absolute,height));layout.RowStyles.Add(new(SizeType.Percent,100));layout.RowStyles.Add(new(SizeType.Absolute,48));
            var tools=new FlowLayoutPanel{Dock=DockStyle.Fill};tools.Controls.AddRange([list,view,export,details,delete,newer,older]);layout.Controls.Add(tools,0,0);layout.Controls.Add(summary,0,1);
            foreach(var title in new[]{"#","账号","密码","状态","验证耗时","SRP计算耗时","超时次数","设备ID（缩略）","设备型号","OS版本","使用","HTTP","业务码","阶段","原因","苹果原始原因","超时详情"})rows.Columns.Add(new DataGridViewTextBoxColumn{HeaderText=title,SortMode=DataGridViewColumnSortMode.NotSortable});layout.Controls.Add(rows,0,2);
            var pager=new FlowLayoutPanel{Dock=DockStyle.Fill};pager.Controls.AddRange([category,email,search,previous,pageInfo,next]);layout.Controls.Add(pager,0,3);Controls.Add(layout);
            category.Items.AddRange(FileCategories.Select(FileStatus).Cast<object>().ToArray());category.Items[0]="全部行";category.SelectedIndex=0;
            view.Click+=async(_,_)=>await ViewAsync();list.SelectedIndexChanged+=async(_,_)=>await ViewAsync();delete.Click+=async(_,_)=>await DeleteAsync();newer.Click+=async(_,_)=>{offset=Math.Max(0,offset-50);await LoadAsync();};older.Click+=async(_,_)=>{offset+=50;await LoadAsync();};
            previous.Visible=next.Visible=false;search.Click+=async(_,_)=>{var input=email.Text.Trim();if(!ValidPreviewEmail(input)){summary.Text="请输入完整邮箱，不支持模糊查询；留空可恢复预览。";return;}query=input;rows.Rows.Clear();await RowsAsync();};email.KeyDown+=(_,e)=>{if(e.KeyCode==Keys.Enter){e.SuppressKeyPress=true;search.PerformClick();}};previous.Click+=async(_,_)=>{page=Math.Max(1,page-1);await RowsAsync();};next.Click+=async(_,_)=>{page++;await RowsAsync();};category.SelectedIndexChanged+=async(_,_)=>{page=1;await RowsAsync();};export.Click+=async(_,_)=>await ExportAsync();details.Click+=async(_,_)=>await ExportAsync(true);Shown+=async(_,_)=>await LoadAsync();
        }
        private async Task LoadAsync()
        {
            try{var data=await host.ApiAsync<TaskHistoryPage>($"/files/history?offset={offset}&limit=50&resultsOnly=true");if(IsDisposed)return;items=data?.Items??[];list.Items.Clear();foreach(var item in items)list.Items.Add($"{HistoryTime(item.CreatedUtc)} · {item.Name} · {item.State} · {item.RowsCommitted:N0}行");newer.Enabled=offset>0;older.Enabled=offset+items.Count<(data?.Total??0);delete.Enabled=view.Enabled=items.Count>0;if(items.Count>0)list.SelectedIndex=0;}
            catch{if(!IsDisposed)summary.Text="历史读取失败，请检查后台和数据库。";}
        }
        private async Task ViewAsync()
        {
            if(loading||list.SelectedIndex<0)return;loading=true;try{var item=items[list.SelectedIndex];selected=await host.ApiAsync<DataFileView>("/files/"+item.Id);if(IsDisposed||selected is null)return;page=1;category.SelectedIndex=0;await RowsAsync();}
            catch{if(!IsDisposed)summary.Text="历史结果不可用：源TXT或索引可能丢失。";}finally{loading=false;}
        }
        private async Task RowsAsync()
        {
            var task=selected;if(task is null)return;var asked=page;var askedQuery=query;var filter=FileCategories[Math.Max(0,category.SelectedIndex)];
            var first=Math.Max(1,task.StartRow);var suggested=first+task.RowsCommitted;summary.Text=$"{HistoryTime(task.CreatedUtc)} · {task.Name} · {task.State}{(task.Paused?"（暂停）":"")} · 从第 {first:N0} 行开始 · 本次完成 {task.RowsCommitted:N0} 行 · 下次建议第 {suggested:N0} 行\n"+string.Join("  ",FileCategories.Skip(1).Take(8).Select(k=>$"{FileStatus(k)} {task.Counts.GetValueOrDefault(k):N0}"))+"\n目录：data/"+task.ResultDirectory+"\n点击历史任务即可查看详情并导出。历史只读；暂停、继续和停止仅作用于主界面当前运行任务。";
            try{var data=await host.ApiAsync<DataFilePage>($"/files/{task.Id}/rows?page=1&size=100&category={filter}&preview=true&query={Uri.EscapeDataString(askedQuery)}");if(IsDisposed||selected?.Id!=task.Id||asked!=page||askedQuery!=query||filter!=FileCategories[Math.Max(0,category.SelectedIndex)]||data is null)return;rows.Rows.Clear();foreach(var row in data.Rows.Take(100))rows.Rows.Add(FileCells(row));pageInfo.Text=$"预览 {Math.Min(100,data.Rows.Count)}/100 条{(data.HasMore?"（还有更多）":"")} · 更多结果请输入完整邮箱查询";previous.Enabled=next.Enabled=false;export.Enabled=task.State!="Running"&&task.RowsCommitted>0;}
            catch{if(!IsDisposed){rows.Rows.Clear();summary.Text+="\n无法读取原行：原始TXT需保留原位且未修改。";}}
        }
        private async Task DeleteAsync()
        {
            if(list.SelectedIndex<0||loading)return;var item=items[list.SelectedIndex];if(MessageBox.Show(this,$"删除 {item.Name} 的历史结果、索引和调试日志？\n外部原始TXT保留。此操作不可撤销。","删除历史任务",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            try{await host.ApiAsync<object>("/files/history/"+item.Id+"/delete",HttpMethod.Post,new ClearDataRequest{Confirm=true});if(selected?.Id==item.Id){selected=null;rows.Rows.Clear();summary.Text="历史任务已删除；原始TXT保留。";}if(host.currentDataFile?.Id==item.Id){host.currentDataFile=null;host.fileSelectionEpoch++;host.grid.Rows.Clear();host.ApplyEmptySummary();}await LoadAsync();}
            catch{if(!IsDisposed)summary.Text="删除未完成：运行/暂停/导出中的任务不能删除，请先终止。";}
        }
        private async Task ExportAsync(bool includeDetails=false)
        {
            if(selected is null||selected.State=="Running"||includeDetails&&selected.SqliteResultsVersion==0)return;
            var exportCategory=FileCategories[Math.Max(0,category.SelectedIndex)];
            var exportRows=exportCategory=="all"?selected.RowsCommitted:selected.Counts.GetValueOrDefault(exportCategory);
            var categoryName=exportCategory=="all"?"全部行":FileStatus(exportCategory);
            var exportTime=DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd_HH-mm-ss",System.Globalization.CultureInfo.InvariantCulture);
            using var picker=new SaveFileDialog{Filter="TXT|*.txt",FileName=$"{exportTime}_{categoryName}({exportRows.ToString(System.Globalization.CultureInfo.InvariantCulture)})_{(includeDetails?"业务详情":"账号密码")}.txt",DefaultExt="txt",AddExtension=true};if(picker.ShowDialog(this)!=DialogResult.OK)return;
            if(items.Any(x=>string.Equals(Path.GetFullPath(picker.FileName),Path.GetFullPath(x.SourcePath),StringComparison.OrdinalIgnoreCase))){summary.Text="不能覆盖原始TXT。";return;}
            export.Enabled=false;try{var job=await host.ApiAsync<FileExportView>($"/files/{selected.Id}/exports?category={exportCategory}&format={(includeDetails?"details":"accountPasswordBundle")}",HttpMethod.Post);while(job?.State=="Running"){await Task.Delay(300);job=await host.ApiAsync<FileExportView>("/file-exports/"+job.Id);}if(job?.State!="Completed")throw new IOException(job?.Error??"导出未完成");var ticket=await host.ApiAsync<System.Text.Json.JsonElement>("/file-exports/"+job.Id+"/download-ticket",HttpMethod.Post);using var response=await host.http.GetAsync(host.baseUrl+ticket.GetProperty("url").GetString(),HttpCompletionOption.ResponseHeadersRead);response.EnsureSuccessStatusCode();await using var input=await response.Content.ReadAsStreamAsync();var destination=job.Name.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)?Path.ChangeExtension(picker.FileName,".zip"):picker.FileName;if(!string.Equals(destination,picker.FileName,StringComparison.OrdinalIgnoreCase)&&File.Exists(destination)&&MessageBox.Show(this,"ZIP目标已存在，是否覆盖？\n"+destination,"确认覆盖",MessageBoxButtons.YesNo,MessageBoxIcon.Warning)!=DialogResult.Yes)return;await using var output=File.Create(destination);await input.CopyToAsync(output);if(!IsDisposed)summary.Text+="\n导出完成。"+(job.RejectedRows>0?$" 不完整数据 {job.RejectedRows:N0} 行已单列到ZIP异常行清单。":"");}
            catch(Exception error){if(!IsDisposed)summary.Text+="\n导出未完成："+(error is IOException?DisplayText(error.Message):"请检查源TXT、后台或目标权限。");}finally{if(!IsDisposed)export.Enabled=true;}
        }
        internal int BoundedPreviewContract(DataFileView task)
        {selected=task;RowsAsync().GetAwaiter().GetResult();return rows.Rows.Count;}
        internal object Contract(string? screenshot)
        {
            var task=new DataFileView{Id="saved-fixture",Name="saved-results.txt",State="Completed",Mode="LocalMock_AccountPassword_NoNetwork",Concurrency=1,RowsCommitted=205,Counts=new(){["Locked"]=205}};
            var calls=new List<string>();var item=new TaskHistoryItem{Id=task.Id,Name=task.Name,View=task,RowsCommitted=205,SourceAvailable=true,SourcePath="FIXTURE.txt"};
            host.contractApi=(path,body)=>{calls.Add(path);if(path.StartsWith("/files/history?"))return new TaskHistoryPage{Total=1,Items=[item]};if(path=="/files/"+task.Id)return task;if(path.Contains("/rows?"))return new DataFilePage{Total=205,Rows=[new(){LineNumber=1,Preview="fixture----MockOnly",Account="fixture",Password="MockOnly",Status="Locked",DeviceId="baseid-fixture-0123456789",DeviceModel="MacBookPro14,3",DeviceOsVersion="macOS 10.13.6 (17G65)",DeviceUsed=6,DeviceMaxUses=30,HttpStatus=423,HttpIsSimulated=true,BusinessCode="MOCK_LOCKED",Reason="锁定（模拟）"}]};throw new InvalidOperationException(path);};
            try
            {
                LoadAsync().GetAwaiter().GetResult();ViewAsync().GetAwaiter().GetResult();
                if(screenshot is not null){Opacity=0;ShowInTaskbar=false;Show();Application.DoEvents();using var bitmap=new Bitmap(Width,Height);DrawToBitmap(bitmap,new Rectangle(0,0,Width,Height));bitmap.Save(screenshot,System.Drawing.Imaging.ImageFormat.Png);Hide();}
                return new{historyUiVersion=5,batchSize=1000,clearButtonMounted=host.clearDataButton.Parent is not null,clearConfirmation=true,readOnly=true,startDisabled=true,category=category.SelectedIndex,page,gridRows=rows.Rows.Count,exportButtonText=export.Text,exportInTopToolbar=export.Parent==view.Parent,exportFormat="accountPassword",deviceColumn=rows.Columns.Cast<DataGridViewColumn>().Any(c=>c.HeaderText.StartsWith("设备ID")),deviceModelColumn=rows.Columns.Cast<DataGridViewColumn>().Any(c=>c.HeaderText=="设备型号"),deviceOsColumn=rows.Columns.Cast<DataGridViewColumn>().Any(c=>c.HeaderText=="OS版本"),verificationElapsedColumn=rows.Columns.Cast<DataGridViewColumn>().Any(c=>c.HeaderText=="验证耗时"),srpComputeColumn=rows.Columns.Cast<DataGridViewColumn>().Any(c=>c.HeaderText=="SRP计算耗时"),timeoutCountColumn=rows.Columns.Cast<DataGridViewColumn>().Any(c=>c.HeaderText=="超时次数"),deviceUsage=rows.Rows.Count>0?rows.Rows[0].Cells[10].Value:null,firstReason=rows.Rows.Count>0?rows.Rows[0].Cells[14].Value:null,firstStatus=rows.Rows.Count>0?rows.Rows[0].Cells[3].Value:null,locked=task.Counts["Locked"].ToString(),context=summary.Text,headerOnly=host.historyList.Parent is null,independentPage=host.currentDataFile?.Id=="active-main",viewAndDeleteButtons=view.Parent is not null&&delete.Parent is not null,calls};
            }
            finally{host.contractApi=null;}
        }
    }
    private void ApplyEmptySummary()
    {
        categoryPreviewCache.Clear();previewCacheTask="";
        foreach(var key in MetricKeys)metricLabels[key].Text=key==MetricKeys[3]?"—":"0";runProgress.Value=0;progressCaption.Text="未选择任务";tableTitle.Text="当前任务结果";UpdateButtons();
    }
    internal object HistoryPageContract(string? screenshot=null)
    {
        activityTimer.Stop();baseUrl="http://127.0.0.1/";currentDataFile=new(){Id="active-main",State="Running",Mode="LocalMock_AccountPassword_NoNetwork",Concurrency=1};
        try{using var page=new HistoryResultsForm(this);return page.Contract(screenshot);}finally{baseUrl="";}
    }
}
