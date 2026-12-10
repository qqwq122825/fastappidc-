using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
using Node.Probes;
using Node.Real.Facade;
using OfflineTaskUiHost;

var syntheticSecret=Guid.NewGuid().ToString("N");
var observed=new SortedDictionary<string,object?>();
var root=Path.Combine(Path.GetTempPath(),"local-ui-regression-"+Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var json=new JsonSerializerOptions(JsonSerializerDefaults.Web);
var owner=Guid.Parse("11111111-1111-1111-1111-111111111111");
var flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
object Get(object o,string name)=>o.GetType().GetField(name,flags)!.GetValue(o)!;
void Set(object o,string name,object? value)=>o.GetType().GetField(name,flags)!.SetValue(o,value);
DataFileWorkspace Workspace(string folder,bool ephemeral=false)=>new(folder,DispatchProxy.Create<IDeviceRegistrar,NeverCalled>(),DispatchProxy.Create<IAccountVerifier,NeverCalled>(),ephemeral);
void RemoveHistory(DataFileWorkspace ws) { if(ws.EphemeralHistory)foreach(var f in new[]{ws.HistoryDatabasePath,ws.HistoryDatabasePath+"-wal",ws.HistoryDatabasePath+"-shm"})if(File.Exists(f))File.Delete(f); }
RealTaskFacade Facade(DataFileWorkspace ws,string dir) {
 var f=(RealTaskFacade)RuntimeHelpers.GetUninitializedObject(typeof(RealTaskFacade));
 Set(f,"workspace",ws);Set(f,"dataRoot",dir);Set(f,"store",new ProviderSettingsStore(dir));Set(f,"pools",new Dictionary<string,ProxyPoolService>());Set(f,"poolSync",new object());Set(f,"stopping",new CancellationTokenSource());return f;
}
void Require(bool value,string name){if(!value)throw new InvalidOperationException("Fixture invariant: "+name);}
try {
 foreach(var ephemeral in new[]{false,true}) {
  var dir=Path.Combine(root,"clear-"+ephemeral);using var ws=Workspace(dir,ephemeral);
  File.WriteAllText(Path.Combine(dir,"provider-settings.json"),"settings-sentinel");
  var external=Path.Combine(root,"external-"+ephemeral+".txt");File.WriteAllText(external,"external-sentinel");
  File.WriteAllText(Path.Combine(dir,"file-cache","cache.txt"),"cache");File.WriteAllText(Path.Combine(dir,"tasks","task.txt"),"task");
  bool cleared;try{ws.ClearData();cleared=true;}catch(IOException e){cleared=false;observed["clear_"+ephemeral+"_error"]=e.Message;}
  observed["clear_"+ephemeral]=cleared;
  Require(File.ReadAllText(external)=="external-sentinel"&&File.ReadAllText(Path.Combine(dir,"provider-settings.json"))=="settings-sentinel","source/settings preserved");
  if(cleared)Require(!Directory.EnumerateFileSystemEntries(Path.Combine(dir,"tasks")).Any()&&!Directory.EnumerateFileSystemEntries(Path.Combine(dir,"file-cache")).Any(),"cache cleared");
  ws.Dispose();RemoveHistory(ws);
 }
 using(var ws=Workspace(Path.Combine(root,"link-guard"))) {
  var external=Path.Combine(root,"outside");Directory.CreateDirectory(external);File.WriteAllText(Path.Combine(external,"keep.txt"),"keep");
  Directory.CreateSymbolicLink(Path.Combine(root,"link-guard","file-cache","link"),external);
  bool rejected=false;try{ws.ClearData();}catch(IOException){rejected=true;}
  observed["symlink_guard_preserved"]=rejected&&File.ReadAllText(Path.Combine(external,"keep.txt"))=="keep";
  Directory.Delete(Path.Combine(root,"link-guard","file-cache","link"));
 }
 var data=Path.Combine(root,"exports");using var lab=Workspace(data);var facade=Facade(lab,data);var store=new ProviderSettingsStore(data);
 // Seed a single inert LOCAL result directly. Neither registration nor verification is invoked.
 var source=Path.Combine(root,"local-input.txt");File.WriteAllText(source,"fixture@example.test----inert\nsecond@example.test----inert\nskipped@example.test----inert\n");
 var ready=lab.StartLocal(owner.ToString("N"),source,true);
 var jobs=(IDictionary)Get(lab,"jobs");var job=jobs[owner.ToString("N")+":"+ready.Id]!;var folder=(string)Get(job,"Folder");
 var sqlType=typeof(DataFileWorkspace).Assembly.GetType("Node.Engine.SqliteResultStore")!;
 using(var sql=(IDisposable)Activator.CreateInstance(sqlType,folder,ready.Id,false)!) {
  sqlType.GetMethod("Append")!.Invoke(sql,new object?[]{1L,new AccountCredentials("fixture@example.test",syntheticSecret),"Other",0L,29L,new VerificationEvidence(200,"LOCAL_FIXTURE",Reason:"local-fixture-reason",IsSimulated:true){Stage=1},0,7,0,0,0,0,0,0});
  foreach(var (line,account,category) in new[]{(2L,"second@example.test","PasswordCorrect"),(3L,"skipped@example.test","Skipped"),(4L,"unacknowledged@example.test","Other")})
   sqlType.GetMethod("Append")!.Invoke(sql,new object?[]{line,new AccountCredentials(account,syntheticSecret),category,0L,29L,new VerificationEvidence(IsSimulated:true),0,0,0,0,0,0,0,0});
  Require((long)sqlType.GetMethod("Count")!.Invoke(null,[folder])! == 0,"uncommitted transaction invisible");
  sqlType.GetMethod("Flush")!.Invoke(sql,null);
  Require((long)sqlType.GetMethod("Count")!.Invoke(null,[folder])! == 4,"SQLite transaction durable before metadata acknowledgement");
  observed["uncommitted_rows_invisible"]=true;
 }
 var counts=DataFileWorkspace.Categories.ToDictionary(x=>x,_=>0L);counts["Other"]=1;counts["PasswordCorrect"]=1;counts["Skipped"]=1;
 var view=ready with{State="Completed",Mode="LocalFixture",SqliteResultsVersion=1,RowsCommitted=3,RowsFinished=3,RowsRead=3,StartRow=1,Counts=counts};Set(job,"View",view);Set(job,"DurableCounts",new Dictionary<string,long>(counts));
 typeof(DataFileWorkspace).GetMethod("Save",flags)!.Invoke(lab,[job]);
 var route=HostRouting.Create(facade,store,owner);
 using(var cold=Workspace(data)) {
  var recovered=cold.Get(owner.ToString("N"),ready.Id);
  Require(recovered.RowsCommitted==3&&recovered.Counts.Values.Sum()==3,"cold prefix/count agreement");
  Require(cold.PageCommitted(owner.ToString("N"),ready.Id,"all",1,100).Rows.Count==3,"extra SQL row not silently adopted");
  Require(cold.PageCommitted(owner.ToString("N"),ready.Id,"all",1,100,"unacknowledged@example.test").Total==0,"unacknowledged prefix not searchable");
  observed["recovery_prefix_counts_rows"]=new[]{3,3,3};
 }
 var wrongCategory=(DataFilePage)(await route($"/files/{ready.Id}/rows?category=PasswordCorrect&query=fixture%40example.test",HttpMethod.Get,null,default))!;
 Require(wrongCategory.Total==0&&wrongCategory.Rows.Count==0,"category AND query");
 var preserved=lab.PageCommitted(owner.ToString("N"),ready.Id,"all",1,100).Rows.Single(row=>row.LineNumber==1);
 Require(preserved.Account=="fixture@example.test"&&preserved.Password==syntheticSecret,"original plaintext account/password storage and reads unchanged");
 observed["plaintext_credentials_round_trip_unchanged"]=true;
 var nativeMissing=(DataFilePage)(await route($"/files/{ready.Id}/rows?query=absent%40example.test",HttpMethod.Get,null,default))!;
 var nativeMatch=(DataFilePage)(await route($"/files/{ready.Id}/rows?query=fixture%40example.test",HttpMethod.Get,null,default))!;
 observed["native_missing_query_rows"]=nativeMissing.Rows.Count;observed["native_missing_query_total"]=nativeMissing.Total;
 observed["native_matching_query_rows"]=nativeMatch.Rows.Count;

 async Task<FileExportView> Finish(FileExportView export) {var until=DateTime.UtcNow.AddSeconds(15);while(export.State=="Running"){Require(DateTime.UtcNow<until,"export timeout");await Task.Delay(10);export=lab.GetExport(owner.ToString("N"),export.Id);}Require(export.State=="Completed","export complete: "+export.Error);return export;}
 var details=await Finish((FileExportView)(await route($"/files/{ready.Id}/exports?category=all&format=details",HttpMethod.Post,null,default))!);
 Require(details.RowsWritten==3,"export count equals acknowledged prefix");
 observed["native_details_format"]=details.Format;
 var detailBytes=File.ReadAllBytes(lab.ExportDownloadPath(owner.ToString("N"),details.Id));
 Require(Encoding.UTF8.GetString(detailBytes).Contains(syntheticSecret),"original plaintext details export unchanged");
 observed["native_details_columns"]=Encoding.UTF8.GetString(detailBytes).Contains("\tOther\t");
 var normal=await Finish((FileExportView)(await route($"/files/{ready.Id}/exports?category=all",HttpMethod.Post,null,default))!);
 observed["default_export_unchanged"]=normal.Format=="accountPasswordBundle";
 var cancelId=Guid.NewGuid().ToString("N");using var cancel=new CancellationTokenSource();
 ((IDictionary)Get(lab,"exports"))[owner.ToString("N")+":"+cancelId]=(new FileExportView{Id=cancelId,FileId=ready.Id,State="Running"},cancel);
 await route("/file-exports/"+cancelId+"/cancel",HttpMethod.Post,null,default);
 observed["native_cancel_signalled"]=cancel.IsCancellationRequested;
 ((IDictionary)Get(lab,"exports")).Remove(owner.ToString("N")+":"+cancelId);
 // Hold the workspace mutex to model slow storage; the calling (UI) thread must receive a Task promptly.
 var sync=Get(lab,"sync");using var entered=new ManualResetEventSlim();using var returned=new ManualResetEventSlim();Exception? threadError=null;
 var thread=new Thread(()=>{try{entered.Set();var pending=route($"/files/{ready.Id}/rows?category=all&page=1&size=100",HttpMethod.Get,null,default);returned.Set();pending.GetAwaiter().GetResult();}catch(Exception e){threadError=e;returned.Set();}});
 lock(sync){thread.Start();Require(entered.Wait(5000),"paging caller started");observed["paging_returns_while_storage_blocked"]=returned.Wait(1000);}
 Require(thread.Join(10000)&&threadError is null,"paging completes after release");
 var builder=WebApplication.CreateBuilder();builder.Logging.ClearProviders();await using var app=builder.Build();HostEndpoints.Map(app,facade,store,owner);
 async Task<(int Status,byte[] Bytes,string Type)> Http(string pattern,string method,string id,string query="") {
  var endpoint=((IEndpointRouteBuilder)app).DataSources.SelectMany(s=>s.Endpoints).OfType<RouteEndpoint>().Single(e=>e.RoutePattern.RawText==pattern&&e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));
  var context=new DefaultHttpContext{RequestServices=app.Services};context.Request.Method=method;context.Request.RouteValues["id"]=id;context.Request.QueryString=new QueryString(query);context.Response.Body=new MemoryStream();
  await endpoint.RequestDelegate!(context);return(context.Response.StatusCode,((MemoryStream)context.Response.Body).ToArray(),context.Response.ContentType??"");
 }
 var queryMissing=await Http("/files/{id:guid}/rows","GET",ready.Id,"?query=absent%40example.test");
 var queryMatch=await Http("/files/{id:guid}/rows","GET",ready.Id,"?query=fixture%40example.test");
 var missingPage=JsonSerializer.Deserialize<DataFilePage>(queryMissing.Bytes,json)!;
 observed["http_missing_query_rows"]=missingPage.Rows.Count;observed["http_missing_query_total"]=missingPage.Total;
 observed["http_matching_query_rows"]=JsonSerializer.Deserialize<DataFilePage>(queryMatch.Bytes,json)!.Rows.Count;
 var invalidQuery=await Http("/files/{id:guid}/rows","GET",ready.Id,"?query=partial");observed["http_invalid_query_status"]=invalidQuery.Status;
 var unknownCancel=await Http("/file-exports/{id}/cancel","POST",Guid.NewGuid().ToString("N"));observed["unknown_cancel_status"]=unknownCancel.Status;
 var exported=await Http("/files/{id:guid}/exports","POST",ready.Id,"?category=all&format=details");Require(exported.Status==200,"HTTP export response");
 var webDetails=await Finish(JsonSerializer.Deserialize<FileExportView>(exported.Bytes,json)!);observed["http_details_format"]=webDetails.Format;
 var download=await Http("/file-exports/{id}/download","GET",webDetails.Id);
 observed["download_status"]=download.Status;observed["download_exact_file"]=download.Bytes.SequenceEqual(File.ReadAllBytes(lab.ExportDownloadPath(owner.ToString("N"),webDetails.Id)));observed["download_text_type"]=download.Type.StartsWith("text/plain");
 var invalid=await Http("/files/{id:guid}/exports","POST",ready.Id,"?category=all&format=not-a-format");
 if(invalid.Status==200)await Finish(JsonSerializer.Deserialize<FileExportView>(invalid.Bytes,json)!);
 observed["invalid_export_format_rejected"]=invalid.Status==400;
 // Shutdown fixture has only a controllable local Task: no network, devices, accounts or Windows GUI.
 var closeRoot=Path.Combine(root,"close");var closing=Workspace(closeRoot);var closeFacade=Facade(closing,closeRoot);
 var internalJobType=typeof(DataFileWorkspace).GetNestedType("Job",BindingFlags.NonPublic)!;var closingJob=Activator.CreateInstance(internalJobType)!;
 var drained=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);Set(closingJob,"Runner",drained.Task);((IDictionary)Get(closing,"jobs"))["fixture"]=closingJob;
 using var closeStarted=new ManualResetEventSlim();using var closeReturned=new ManualResetEventSlim();Task? disposal=null;Exception? closeError=null;
 var closeThread=new Thread(()=>{try{closeStarted.Set();disposal=closeFacade.DisposeAsync().AsTask();closeReturned.Set();disposal.GetAwaiter().GetResult();}catch(Exception e){closeError=e;closeReturned.Set();}});
 closeThread.Start();Require(closeStarted.Wait(5000),"close caller started");var promptly=closeReturned.Wait(1000);observed["dispose_returns_before_drain"]=promptly;
 observed["shutdown_deadline_observable"]=promptly&&disposal is not null&&!disposal.Wait(30);
 drained.SetResult();Require(closeThread.Join(10000)&&closeError is null,"dispose completes after drain");observed["dispose_completed_after_drain"]=disposal!.IsCompletedSuccessfully;
 await closeFacade.DisposeAsync();
 // Follow-up close semantics: no fixed wait; idle completes synchronously,
 // active work is allowed to finish before the shared token is cancelled.
 var idleRoot=Path.Combine(root,"idle-close");var idleWs=Workspace(idleRoot);var idleFacade=Facade(idleWs,idleRoot);
 var idleClock=System.Diagnostics.Stopwatch.StartNew();var idleClose=idleFacade.DisposeAsync();
 Require(idleClose.IsCompletedSuccessfully,"idle close must complete immediately without fixed wait");await idleClose;
 bool closedRejectsNewWork=false;try{idleWs.CreateUpload("fixture",new UploadFileRequest{Name="inert.txt",Size=0});}catch(ObjectDisposedException){closedRejectsNewWork=true;}
 Require(closedRejectsNewWork,"closed workspace cannot accept new work");
 observed["idle_close_completed_synchronously"]=true;observed["idle_close_ms"]=idleClock.Elapsed.TotalMilliseconds;
 var workRoot=Path.Combine(root,"work-close");var working=Workspace(workRoot);var workingFacade=Facade(working,workRoot);
 var workingJob=Activator.CreateInstance(internalJobType)!;var workDone=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
 var stopSource=(CancellationTokenSource)Get(working,"stopping");
 using var workToken=CancellationTokenSource.CreateLinkedTokenSource(stopSource.Token);
 Set(workingJob,"Runner",workDone.Task);Set(workingJob,"Cancellation",workToken);((IDictionary)Get(working,"jobs"))["work"]=workingJob;
 var closeWork=workingFacade.DisposeAsync().AsTask();await Task.Delay(40);
 Require(!closeWork.IsCompleted&&!workToken.IsCancellationRequested,"active work must finish rather than be force-cancelled");
 Require(ReferenceEquals(closeWork,workingFacade.DisposeAsync().AsTask()),"repeated close shares the drain");
 workDone.SetResult();await closeWork.WaitAsync(TimeSpan.FromSeconds(5));
 observed["active_close_waits_only_until_work_finishes"]=true;observed["repeated_close_shared_completion"]=true;
 // An injected disk failure must fault shutdown, never be reported as saved.
 var failureRoot=Path.Combine(root,"save-failure");var failed=Workspace(failureRoot);
 var failedJob=Activator.CreateInstance(internalJobType)!;Set(failedJob,"PersistenceFailure",new IOException("synthetic disk full"));
 ((IDictionary)Get(failed,"jobs"))["fixture"]=failedJob;
 bool failureObserved=false;try{await failed.DisposeAsync();}catch(IOException){failureObserved=true;}
 Require(failureObserved,"persistence failure observable on shutdown");observed["shutdown_save_failure_observable"]=true;
 Require(nativeMissing.Rows.Count==0&&nativeMissing.Total==0&&nativeMatch.Rows.Count==1,"native query reaches SQLite");
 Require(missingPage.Rows.Count==0&&missingPage.Total==0&&invalidQuery.Status==400,"HTTP query reaches SQLite and rejects invalid email");
 Require(unknownCancel.Status==404,"unknown cancel not fake success");
 observed["business_interface_calls"]=NeverCalled.Calls;observed["external_requests"]=0;
 Require(NeverCalled.Calls==0,"no business calls");
 var exportsDrainedAt=DateTime.UtcNow.AddSeconds(3);
 while(((IDictionary)Get(lab,"exportRunners")).Count>0&&DateTime.UtcNow<exportsDrainedAt)await Task.Delay(10);
 Require(((IDictionary)Get(lab,"exportRunners")).Count==0,"completed export Task objects must be released");
 observed["completed_export_runner_cache_entries"]=0;
 Console.WriteLine(JsonSerializer.Serialize(observed,new JsonSerializerOptions{WriteIndented=true}));
} finally {Directory.Delete(root,true);}
public class NeverCalled:DispatchProxy {
 public static int Calls;
 protected override object? Invoke(MethodInfo? method,object?[]? args){Interlocked.Increment(ref Calls);throw new InvalidOperationException("Business operations prohibited in this fixture.");}
}
