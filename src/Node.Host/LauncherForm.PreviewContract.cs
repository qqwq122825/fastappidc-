using Node.Contracts;
namespace Node.Host;
internal sealed partial class LauncherForm
{
 internal object PreviewUiContract()
 {
  activityTimer.Stop();var calls=new List<string>();var view=new DataFileView{Id="preview-fixture",State="Completed",SqliteResultsVersion=1,RowsCommitted=150000,Mode="LocalMock_AccountPassword_NoNetwork",Counts=new(){["PasswordCorrect"]=150000}};
  baseUrl="http://127.0.0.1/";currentDataFile=view;SetResultsView(true);
  contractApi=(path,body)=>
  {
   calls.Add(path);if(path=="/files/current")return view;
   if(path.Contains("/rows?"))return new DataFilePage{Preview=true,HasMore=true,Page=1,PageSize=100,Rows=Enumerable.Range(1,path.Contains("needle%40example.test")?17:205).Select(i=>new DataFileRow{LineNumber=i,Account="fixture@example.test",Password="SyntheticOnly",Status="PasswordCorrect"}).ToList()};
   throw new InvalidOperationException(path);
  };
  try
  {
   resultQuery="";fileRowsStamp="";PollDataFileAsync().GetAwaiter().GetResult();var first=grid.Rows.Count;
   resultQuery="needle@example.test";fileRowsStamp="";PollDataFileAsync().GetAwaiter().GetResult();var query=grid.Rows.Count;
   resultQuery="";fileRowsStamp="";PollDataFileAsync().GetAwaiter().GetResult();var reset=grid.Rows.Count;
   using var history=new HistoryResultsForm(this);var historyRows=history.BoundedPreviewContract(view);
   if(first!=100||query!=17||reset!=100||historyRows!=100)throw new InvalidOperationException("Preview UI row bounds failed.");
   return new{firstRows=first,queryRows=query,resetRows=reset,historyRows,previewRequests=calls.Count(x=>x.Contains("preview=true")),noPager=!filePrevious.Visible&&!fileNext.Visible};
  }
  finally{contractApi=null;baseUrl="";}
 }
}
