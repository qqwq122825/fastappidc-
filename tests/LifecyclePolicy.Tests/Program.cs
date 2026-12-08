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
 using var ws=new DataFileWorkspace(Path.Combine(dir,"data"),hardware,verify);var src=ws.StartLocal("self",input,true);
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
int CountResults(string folder){using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(folder,"results.sqlite"),Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());c.Open();using var cmd=c.CreateCommand();cmd.CommandText="select count(*) from results";return Convert.ToInt32(cmd.ExecuteScalar());}
// v30: a task lives only inside the process that created it, so a fresh workspace
// must report it as unavailable instead of restoring it from disk.
bool ColdUnavailable(string data,string id){using var cold=new DataFileWorkspace(data);try{cold.Get("self",id);return false;}catch(InvalidOperationException){return true;}}
long DatabaseRows(string data,string id)=>TaskDatabaseInspector.List(data).SingleOrDefault(item=>item.Id==id)?.DatabaseRows??-1;
{
 var dir=Path.Combine(root,"startup");var data=Path.Combine(dir,"data");var v=new Hold("return");using var ws=new DataFileWorkspace(data,accountVerifier:v);
 // v30 keeps no on-disk current.json pointer and no disk task catalogue, so the startup
 // fault is injected on the source file: the startup preflight must reject the changed
 // TXT, release the run permit and leave no task record behind.
 var source=Source(dir);var input=ws.StartLocal("self",source,true);
 File.AppendAllText(source,"tampered-after-preflight----fixture\n");
 string? exception=null;try{ws.StartSimulation("self",input.Id,opts);}catch(Exception e){exception=e.GetType().Name;}
 var tasksAfterFailure=TaskDatabaseInspector.List(data).Count;
 Emit(new{test="startup_failure_releases_permit",exception,busy=ws.IsBusy,verifierCalls=v.Calls,tasks=tasksAfterFailure,stillPointsToInput=ws.Current("self")?.Id==input.Id});
 Check(exception=="InvalidDataException"&&!ws.IsBusy&&v.Calls==0&&tasksAfterFailure==0&&ws.Current("self")?.Id==input.Id,"startup failure left a task or a permit behind");
 v.Release.TrySetResult();var retryInput=ws.StartLocal("self",Source(Path.Combine(dir,"retry")),true);var retry=ws.StartSimulation("self",retryInput.Id,opts);await Until(()=>!ws.IsBusy&&ws.Get("self",retry.Id).State!="Running");
 Emit(new{test="startup_failure_allows_next_task",State=ws.Get("self",retry.Id).State,rows=ws.Get("self",retry.Id).RowsCommitted,v.Calls});
}
foreach(var mode in new[]{"fatal","manifest","late","good"}){
 var dir=Path.Combine(root,mode);var data=Path.Combine(dir,"data");var v=new Hold(mode);string folder,id;
 using(var ws=new DataFileWorkspace(data,accountVerifier:v)){
 var input=ws.StartLocal("self",Source(dir),true);var j=ws.StartSimulation("self",input.Id,opts);folder=Path.Combine(data,j.ResultDirectory);id=j.Id;await v.Started.Task.WaitAsync(TimeSpan.FromSeconds(8));
 var block=Path.Combine(folder,"job.json");var manifestBackup=block+".fixture-backup";if(mode=="manifest"){File.Move(block,manifestBackup);Directory.CreateDirectory(block);}
 ws.Cancel("self",id);
 if(mode=="late")await Until(()=>ws.Get("self",id).RowsRecovered>0);
 var before=ws.Get("self",id);v.Release.TrySetResult();
 await Until(()=>!ws.IsBusy&&ws.Get("self",id).State!="Running");var live=ws.Get("self",id);
 if(mode=="manifest"){Directory.Delete(block);File.Move(manifestBackup,block);}
 var row=ws.Page("self",id,"all",1,10).Rows.FirstOrDefault();var coldUnavailable=ColdUnavailable(data,id);var databaseRows=DatabaseRows(data,id);
 Emit(new{test="stop_"+mode,before.State,before.Stopping,recoveredWhileHeld=before.RowsRecovered,final=live.State,live.Error,live.RowsCommitted,live.RowsRecovered,businessCode=row?.BusinessCode,resultStatus=row?.Status,diskRows=CountResults(folder),metadata=ManifestState(folder),coldUnavailable,databaseRows,live.Paused,finalStopping=live.Stopping,logged=File.Exists(Path.Combine(folder,"errors.txt"))});
 }
}

JsonElement Case(string test)=>observed.Single(x=>x.GetProperty("test").GetString()==test);
foreach(var name in new[]{"slow","fast","slow-stopped","slow-failing"}){var x=Case("cleanup_"+name);Check(x.GetProperty("storedCode").GetString()=="LOCAL_EXPLICIT_RESULT"&&x.GetProperty("RowsRecovered").GetInt64()==0&&x.GetProperty("RowsCommitted").GetInt64()==1,"computed result lost in cleanup "+name);}
Check(Case("cleanup_slow-failing").GetProperty("diagnosticCleanupFailures").GetInt64()>0,"cleanup failure not recorded independently");
var startup=Case("startup_failure_releases_permit");Check(startup.GetProperty("exception").GetString()=="InvalidDataException"&&startup.GetProperty("busy").GetBoolean()==false&&startup.GetProperty("verifierCalls").GetInt32()==0&&startup.GetProperty("tasks").GetInt32()==0&&startup.GetProperty("stillPointsToInput").GetBoolean(),"orphan running startup");
Check(Case("startup_failure_allows_next_task").GetProperty("State").GetString()=="Completed","startup permit not released");
// v30 drops the disk task catalogue, so nothing reconciles job.json after a failed
// terminal metadata write: the file may keep the pre-stop snapshot. The durable
// evidence is results.sqlite (diskRows/databaseRows) plus the reported terminal error.
var fatal=Case("stop_fatal");Check(fatal.GetProperty("final").GetString()=="Failed"&&fatal.GetProperty("metadata").GetString()=="Failed"&&fatal.GetProperty("coldUnavailable").GetBoolean()&&fatal.GetProperty("diskRows").GetInt32()==1&&fatal.GetProperty("databaseRows").GetInt64()==1,"terminal disagreement stop_fatal");
var metadataFault=Case("stop_manifest");Check(metadataFault.GetProperty("final").GetString()=="Failed"&&metadataFault.GetProperty("Error").GetString()!.Contains("job.json")&&metadataFault.GetProperty("metadata").GetString() is "Failed" or "Running"&&metadataFault.GetProperty("coldUnavailable").GetBoolean()&&metadataFault.GetProperty("diskRows").GetInt32()==1&&metadataFault.GetProperty("databaseRows").GetInt64()==1,"terminal disagreement stop_manifest");
var late=Case("stop_late");Check(late.GetProperty("RowsRecovered").GetInt64()==1&&!late.GetProperty("Error").GetString()!.Contains("均已完成")&&late.GetProperty("Error").GetString()!.Contains("未回传占位1行"),"stop overstates completion");Check(Case("stop_good").GetProperty("final").GetString()=="Cancelled","normal stop regression");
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
