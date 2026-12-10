using Node.Contracts;
namespace Node.Host;
internal sealed partial class LauncherForm
{
 internal void PrepareLocalContract(){contractPreview=true;activityTimer.Stop();}
 internal object PreviewUiContract()
 {
  activityTimer.Stop();var calls=new List<string>();var view=new DataFileView{Id="preview-fixture",State="Running",Concurrency=1,SqliteResultsVersion=1,RowsCommitted=150000,Mode="LocalMock_AccountPassword_NoNetwork",Counts=new(){["PasswordCorrect"]=150000}};
  baseUrl="http://127.0.0.1/";currentDataFile=view;SetResultsView(true);
  contractApi=(path,body)=>
  {
   calls.Add(path);if(path=="/files/current")return view;
   if(path.Contains("/rows?"))return new DataFilePage{Preview=true,HasMore=true,Page=1,PageSize=100,Rows=Enumerable.Range(1,path.Contains("needle%40example.test")?17:path.Contains("category=Other")?9:205).Select(i=>new DataFileRow{LineNumber=i,Account="fixture@example.test",Password="SyntheticOnly",Status="PasswordCorrect"}).ToList()};
   throw new InvalidOperationException(path);
  };
  try
  {
   resultQuery="";fileRowsStamp="";PollDataFileAsync().GetAwaiter().GetResult();var first=grid.Rows.Count;if(grid.Rows[0].Cells[0].Value is not long firstLine||firstLine!=106)throw new InvalidOperationException("Native FIFO did not evict oldest105 oversized fixture rows.");
   resultQuery="needle@example.test";fileRowsStamp="";PollDataFileAsync().GetAwaiter().GetResult();var query=grid.Rows.Count;
   resultQuery="";fileRowsStamp="";PollDataFileAsync().GetAwaiter().GetResult();var reset=grid.Rows.Count;
   var allCache=categoryPreviewCache["all"].Rows.Count;
   categoryPreviewCache["Other"]=new(){Preview=true,LiveCache=true,Rows=Enumerable.Range(1,9).Select(i=>new DataFileRow{LineNumber=i,Status="Other"}).ToList()};
   fileCategory.SelectedIndex=8;ShowCachedCategory();var rareCache=grid.Rows.Count;
   fileCategory.SelectedIndex=0;ShowCachedCategory();var allAgain=grid.Rows.Count;
   ApplyFileSummary(view with{State="Running",RowsRead=427680,RowsFinished=427354,TotalRows=0,RowsPerSecond=695.2,Counts=new(){["Locked"]=360450,["NotExists"]=66750,["Other"]=41}});
   var countLabels=new[]{metricLabels["total"].Text,metricLabels["completed"].Text,metricLabels["remaining"].Text,metricLabels["rate"].Text,metricLabels[MetricKeys[7]].Text,metricLabels[MetricKeys[9]].Text};
   if(!countLabels.SequenceEqual(new[]{"42.77万+","42.74万","326+","695.2","36.05万","6.68万"}))throw new InvalidOperationException("Native dashboard count units failed: "+string.Join(",",countLabels));
   if(allCache!=100||rareCache!=9||allAgain!=100||categoryPreviewCache.Values.Any(p=>p.Rows.Count>100))throw new InvalidOperationException("Native independent category caches failed.");
   view=view with{State="Completed"};fileRowsStamp="";PollDataFileAsync().GetAwaiter().GetResult();if(!categoryPreviewCache.TryGetValue("all",out var completed)||completed.Rows.Count!=100)throw new InvalidOperationException("Native terminal category preview was lost.");
   EnsurePreviewCacheTask("different-task");if(categoryPreviewCache.Values.Any(p=>p.Rows.Count!=0))throw new InvalidOperationException("Native old task caches retained.");
   using var history=new HistoryResultsForm(this);var historyRows=history.BoundedPreviewContract(view);
   if(first!=100||query!=17||reset!=100||historyRows!=100)throw new InvalidOperationException("Preview UI row bounds failed.");
   return new{displayPollMs=activityTimer.Interval,terminalCategoryCacheRetained=true,categoryCachesIndependent=true,allCache,rareCache,allAgain,countLabels,firstRows=first,queryRows=query,resetRows=reset,historyRows,previewRequests=calls.Count(x=>x.Contains("preview=true")),noPager=!filePrevious.Visible&&!fileNext.Visible};
  }
  finally{contractApi=null;baseUrl="";}
 }
}
