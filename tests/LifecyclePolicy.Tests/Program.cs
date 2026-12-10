using OfflineFixtures;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
var root=Path.GetFullPath(args.Length>0?args[0]:Path.Combine(Path.GetTempPath(),"lifecycle-policy-"+Guid.NewGuid().ToString("N")));Directory.CreateDirectory(root);
var observed=new List<JsonElement>();
void Emit(object value){observed.Add(JsonSerializer.SerializeToElement(value));Console.WriteLine(JsonSerializer.Serialize(value));}
void Check(bool ok,string why){if(!ok)throw new Exception(why);}
async Task Until(Func<bool> check){var timer=Stopwatch.StartNew();while(!check()){if(timer.Elapsed.TotalSeconds>14)throw new TimeoutException("review fixture");await Task.Delay(15);}}
string Source(string dir){Directory.CreateDirectory(dir);var f=Path.Combine(dir,"synthetic.txt");File.WriteAllText(f,"synthetic-row----no-secret\n");return f;}
foreach(var mode in new[]{"slow","fast","slow-stopped","slow-failing"}){
 var dir=Path.Combine(root,mode);Directory.CreateDirectory(dir);var input=Path.Combine(dir,"input.txt");File.WriteAllText(input,"inert----fixture\n");var hardware=new LocalResource{Reject=mode=="slow-failing"};var verify=new LocalResult();
 using var ws=OfflineWorkspace.Create(Path.Combine(dir,"data"),hardware,verify);var src=ws.StartLocal("self",input,true);
 var job=ws.StartSimulation("self",src.Id,new(){Concurrency=1,UseProxyFlow=false,UseDevicePool=true,DeviceMaxUses=1,DelayMs=1,RowDeadlineSeconds=1,ProxyTimeoutSeconds=10,ValidateRowFormat=false});
 await hardware.Cleaning.Task.WaitAsync(TimeSpan.FromSeconds(8));var watch=Stopwatch.StartNew();
 if(mode=="slow-stopped") ws.Cancel("self",job.Id);
 if(mode!="fast") await Task.Delay(3100);
 var mid=ws.Get("self",job.Id);hardware.Release.TrySetResult();var held=watch.ElapsedMilliseconds;
 while(ws.Get("self",job.Id).State=="Running"||ws.IsBusy){if(watch.ElapsedMilliseconds>16000)throw new TimeoutException("cleanup fixture did not finish");await Task.Delay(10);}
 var done=ws.Get("self",job.Id);var row=ws.Page("self",job.Id,"all",1,10).Rows.Single();
 Emit(new{test="cleanup_"+mode,mode,cleanupHeldMs=held,computed=verify.Computed,cleaned=hardware.Succeeded,whileCleaningCommitted=mid.RowsCommitted,whileCleaningRecovered=mid.RowsRecovered,done.State,done.RowsRecovered,done.RowsCommitted,done.Error,storedCode=row.BusinessCode,cleanupFailures=ws.DevicePoolDisplay.Read().CleanupFailures,diagnosticCleanupFailures=JsonDocument.Parse(File.ReadAllText(Path.Combine(dir,"data",job.ResultDirectory,"task-diagnostics.json"))).RootElement.GetProperty("deviceCleanupFailures").GetInt64()});
}
var opts=new FileSimulationRequest{Concurrency=1,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=1,ProxyTimeoutSeconds=2,UseDevicePool=false,UseProxyFlow=false,ProxyRetryCount=0};
string ManifestState(string folder){using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(folder,"job.json")));return doc.RootElement.GetProperty("view").GetProperty("state").GetString()!;}
string FindSimulation(string data)=>Directory.EnumerateFiles(Path.Combine(data,"tasks"),"job.json",SearchOption.AllDirectories).Single();
string GetID(string manifest){using var doc=JsonDocument.Parse(File.ReadAllText(manifest));return doc.RootElement.GetProperty("view").GetProperty("id").GetString()!;}
int CountResults(string folder){using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(folder,"results.sqlite"),Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());c.Open();using var cmd=c.CreateCommand();cmd.CommandText="select count(*) from results";return Convert.ToInt32(cmd.ExecuteScalar());}
{
 var dir=Path.Combine(root,"startup");var data=Path.Combine(dir,"data");var v=new Hold("return");using var ws=OfflineWorkspace.Create(data,accountVerifier:v);
 var input=ws.StartLocal("self",Source(dir),true);var current=Directory.GetFiles(data,"current.json",SearchOption.AllDirectories).Single();var blocked=current;var pointerBackup=current+".fixture-backup";File.Move(current,pointerBackup);Directory.CreateDirectory(blocked);
 string? exception=null;try{ws.StartSimulation("self",input.Id,opts);}catch(Exception e){exception=e.GetType().Name;}finally{Directory.Delete(blocked);File.Move(pointerBackup,current);}
 var manifest=FindSimulation(data);var folder=Path.GetDirectoryName(manifest)!;var id=GetID(manifest);
 var read=ws.Get("self",id);var list=ws.History("self").Items.Single(i=>i.Id==id).State;var cancel=ws.Cancel("self",id);await Task.Delay(200);
 Emit(new{test="current_pointer_write_failure_during_start",exception,live=read.State,history=list,metadata=ManifestState(folder),busy=ws.IsBusy,verifierCalls=v.Calls,afterCancel=ws.Get("self",id).State,cancel.Stopping,stillPointsToInput=ws.Current("self")?.Id==input.Id});
 using(var cold=OfflineWorkspace.Create(data)){Check(cold.Get("self",id).State=="Failed"&&cold.Page("self",id,"all",1,10).Rows.Count==0,"failed startup cold state");}
 v.Release.TrySetResult();var retryInput=ws.StartLocal("self",Source(Path.Combine(dir,"retry")),true);var retry=ws.StartSimulation("self",retryInput.Id,opts);await Until(()=>!ws.IsBusy&&ws.Get("self",retry.Id).State!="Running");
 Emit(new{test="startup_failure_allows_next_task",State=ws.Get("self",retry.Id).State,rows=ws.Get("self",retry.Id).RowsCommitted,v.Calls});
}
foreach(var mode in new[]{"fatal","manifest","late","good"}){
 var dir=Path.Combine(root,mode);var data=Path.Combine(dir,"data");var v=new Hold(mode);string folder,id;
 using(var ws=OfflineWorkspace.Create(data,accountVerifier:v)){
 var input=ws.StartLocal("self",Source(dir),true);var j=ws.StartSimulation("self",input.Id,opts);folder=Path.Combine(data,j.ResultDirectory);id=j.Id;await v.Started.Task.WaitAsync(TimeSpan.FromSeconds(8));
 var block=Path.Combine(folder,"job.json");var manifestBackup=block+".fixture-backup";if(mode=="manifest"){File.Move(block,manifestBackup);Directory.CreateDirectory(block);}
 ws.Cancel("self",id);
 if(mode=="late")await Until(()=>ws.Get("self",id).RowsRecovered>0);
 var before=ws.Get("self",id);v.Release.TrySetResult();
 await Until(()=>!ws.IsBusy&&ws.Get("self",id).State!="Running");var live=ws.Get("self",id);
 if(mode=="manifest"){Directory.Delete(block);File.Move(manifestBackup,block);}
 var hist=ws.History("self").Items.Single(i=>i.Id==id);var row=ws.Page("self",id,"all",1,10).Rows.FirstOrDefault();using var cold=OfflineWorkspace.Create(data);var reopened=cold.Get("self",id);
 Emit(new{test="stop_"+mode,before.State,before.Stopping,recoveredWhileHeld=before.RowsRecovered,final=live.State,live.Error,live.RowsCommitted,live.RowsRecovered,businessCode=row?.BusinessCode,resultStatus=row?.Status,diskRows=CountResults(folder),metadata=ManifestState(folder),history=hist.State,coldState=reopened.State,coldRowsCommitted=reopened.RowsCommitted,live.Paused,finalStopping=live.Stopping,logged=File.Exists(Path.Combine(folder,"errors.txt"))});
 }
}

{
 var dir=Path.Combine(root,"history-write");var data=Path.Combine(dir,"data");var v=new Hold("good");string folder,id;string metadata,liveState;long liveRows;
 using(var ws=OfflineWorkspace.Create(data,accountVerifier:v))
 {
  var input=ws.StartLocal("self",Source(dir),true);var j=ws.StartSimulation("self",input.Id,opts);folder=Path.Combine(data,j.ResultDirectory);id=j.Id;await v.Started.Task.WaitAsync(TimeSpan.FromSeconds(8));
  var path=ws.HistoryDatabasePath;var backup=path+".fixture-backup";File.Move(path,backup);Directory.CreateDirectory(path);
  try{ws.Cancel("self",id);v.Release.TrySetResult();await Until(()=>!ws.IsBusy&&ws.Get("self",id).State!="Running");await Task.Delay(150);var live=ws.Get("self",id);liveState=live.State;liveRows=live.RowsCommitted;metadata=ManifestState(folder);}
  finally{Directory.Delete(path);File.Move(backup,path);}
 }
 using var cold=OfflineWorkspace.Create(data);var historyFirst=cold.History("self").Items.Single(x=>x.Id==id);var recovered=cold.Get("self",id);var result=cold.Page("self",id,"all",1,10).Rows.Single();
 Emit(new{test="history_write_failure_recovery",liveState,liveRows,metadata,historyState=historyFirst.State,coldState=recovered.State,coldRows=recovered.RowsCommitted,result.BusinessCode,diskRows=CountResults(folder)});
}
{
 var dir=Path.Combine(root,"conflict");var data=Path.Combine(dir,"data");var v=new Hold("good");string folder,id,path;
 using(var ws=OfflineWorkspace.Create(data,accountVerifier:v)){var input=ws.StartLocal("self",Source(dir),true);var j=ws.StartSimulation("self",input.Id,opts);folder=Path.Combine(data,j.ResultDirectory);id=j.Id;path=ws.HistoryDatabasePath;await v.Started.Task.WaitAsync(TimeSpan.FromSeconds(8));v.Release.TrySetResult();await Until(()=>!ws.IsBusy&&ws.Get("self",id).State!="Running");}
 var manifestBefore=File.ReadAllBytes(Path.Combine(folder,"job.json"));
 using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString())){db.Open();using var command=db.CreateCommand();command.CommandText="UPDATE tasks SET state='Failed',view_json=json_set(view_json,'$.State','Failed','$.Error','synthetic terminal conflict') WHERE id=$id";command.Parameters.AddWithValue("$id",id);command.ExecuteNonQuery();}
 bool conflict=false;using(var cold=OfflineWorkspace.Create(data)){try{cold.Get("self",id);}catch(InvalidDataException error){conflict=error.Message.Contains("终态记录冲突");}}
 Emit(new{test="terminal_conflict_is_explicit",conflict,metadataUnchanged=manifestBefore.SequenceEqual(File.ReadAllBytes(Path.Combine(folder,"job.json"))),diskRows=CountResults(folder)});
}
JsonElement Case(string test)=>observed.Single(x=>x.GetProperty("test").GetString()==test);
foreach(var name in new[]{"slow","fast","slow-stopped","slow-failing"}){var x=Case("cleanup_"+name);Check(x.GetProperty("storedCode").GetString()=="LOCAL_EXPLICIT_RESULT"&&x.GetProperty("RowsRecovered").GetInt64()==0&&x.GetProperty("RowsCommitted").GetInt64()==1,"computed result lost in cleanup "+name);}
Check(Case("cleanup_slow-failing").GetProperty("diagnosticCleanupFailures").GetInt64()>0,"cleanup failure not recorded independently");
var startup=Case("current_pointer_write_failure_during_start");Check(startup.GetProperty("live").GetString()=="Failed"&&startup.GetProperty("history").GetString()=="Failed"&&startup.GetProperty("metadata").GetString()=="Failed"&&startup.GetProperty("afterCancel").GetString()=="Failed"&&!startup.GetProperty("busy").GetBoolean()&&!startup.GetProperty("Stopping").GetBoolean()&&startup.GetProperty("verifierCalls").GetInt32()==0,"orphan running startup");
Check(Case("startup_failure_allows_next_task").GetProperty("State").GetString()=="Completed","startup permit not released");
foreach(var name in new[]{"stop_fatal","stop_manifest"}){var x=Case(name);Check(x.GetProperty("final").GetString()=="Failed"&&x.GetProperty("history").GetString()=="Failed"&&x.GetProperty("metadata").GetString()=="Failed"&&x.GetProperty("coldState").GetString()=="Failed"&&x.GetProperty("diskRows").GetInt32()==1&&x.GetProperty("coldRowsCommitted").GetInt64()==1,"terminal disagreement "+name);}
var late=Case("stop_late");Check(late.GetProperty("RowsRecovered").GetInt64()==1&&!late.GetProperty("Error").GetString()!.Contains("均已完成")&&late.GetProperty("Error").GetString()!.Contains("未回传占位1行"),"stop overstates completion");Check(Case("stop_good").GetProperty("final").GetString()=="Cancelled","normal stop regression");
var historyRecovery=Case("history_write_failure_recovery");Check(historyRecovery.GetProperty("liveState").GetString()=="Failed"&&historyRecovery.GetProperty("metadata").GetString()=="Failed"&&historyRecovery.GetProperty("historyState").GetString()=="Failed"&&historyRecovery.GetProperty("coldState").GetString()=="Failed"&&historyRecovery.GetProperty("coldRows").GetInt64()==1&&historyRecovery.GetProperty("BusinessCode").GetString()=="OFFLINE_COMPLETE","history-side fault recovery");
var contradiction=Case("terminal_conflict_is_explicit");Check(contradiction.GetProperty("conflict").GetBoolean()&&contradiction.GetProperty("metadataUnchanged").GetBoolean()&&contradiction.GetProperty("diskRows").GetInt32()==1,"terminal conflict overwrote evidence");
Console.WriteLine(JsonSerializer.Serialize(new{allPassed=true,total=observed.Count,externalRequests=0}));
sealed class LocalResource:IDeviceRegistrar{
 public TaskCompletionSource Cleaning=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);public bool Succeeded,Reject;
 public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest rq,CancellationToken ct)=>Task.FromResult(new RegisteredDevice("inert-resource",DateTimeOffset.UtcNow));
 public async Task RetireAsync(RegisteredDevice d,CancellationToken ct){Cleaning.TrySetResult();await Release.Task.WaitAsync(ct);if(Reject)throw new IOException("synthetic cleanup failure");Succeeded=true;}}
sealed class LocalResult:IAccountVerifier{public string? Computed;public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest req,CancellationToken ct){Computed="LOCAL_EXPLICIT_RESULT";return Task.FromResult(new AccountVerificationResult(AccountOutcome.Other,Evidence:new(null,Computed,"mock","offline result")));}}
sealed class Hold(string kind):IAccountVerifier{
 public TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);public int Calls;
 public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token){
 Interlocked.Increment(ref Calls);await request.Stages!.RunAsync("offline local stage",async ct=>{Started.TrySetResult();if(kind=="late")await Release.Task;else await Release.Task.WaitAsync(ct);},token);
 if(kind=="fatal")throw new InvalidProgramException("synthetic fatal after user stop");
 return new(AccountOutcome.Other,Evidence:new(null,"OFFLINE_COMPLETE","mock","inert result"));}
}
