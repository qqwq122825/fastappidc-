using OfflineFixtures;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
using Node.Engine.Apple;
var reports=new List<JsonElement>();
var root=Path.GetFullPath(args.Length>0?args[0]:Path.Combine(Path.GetTempPath(),"runtime-policy-"+Guid.NewGuid().ToString("N"))); Directory.CreateDirectory(root);
string Input(string label,int n){var file=Path.Combine(root,label+".txt");File.WriteAllLines(file,Enumerable.Range(1,n).Select(i=>"fixture-"+i+"----not-a-secret"));return file;}
async Task Until(Func<bool> test){var timer=Stopwatch.StartNew();while(!test()){if(timer.Elapsed.TotalSeconds>15)throw new TimeoutException();await Task.Delay(20);}}
void Print(object x){reports.Add(JsonSerializer.SerializeToElement(x));Console.WriteLine(JsonSerializer.Serialize(x));}
var f=new Down(); var s=new AppleVerificationSettings{DeviceDirectory=root,AnisetteOrigins=["http://127.0.0.1:1"],GsaEndpoint=new Uri("http://127.0.0.1:1/"),ExtraCaPem=null};
using(var ws=OfflineWorkspace.Create(Path.Combine(root,"stop"),accountVerifier:new AppleGsaVerifier(s,f))){
 var src=ws.StartLocal("self",Input("stop",2),true);var j=ws.StartSimulation("self",src.Id,new(){Concurrency=1,DelayMs=1,RowDeadlineSeconds=1,ValidateRowFormat=false});
 await Until(()=>Volatile.Read(ref f.Calls)>0);var start=Volatile.Read(ref f.Calls);var watch=Stopwatch.StartNew();var stop=ws.Cancel("self",j.Id);await Task.Delay(TimeSpan.FromSeconds(j.StopGraceSeconds+1));
 var after=ws.Get("self",j.Id);Print(new{test="user_stop_during_persistent_preparation",j.StopGraceSeconds,observedMs=watch.ElapsedMilliseconds,stop.Stopping,after.State,after.RowsCommitted,after.RowsRecovered,ws.IsBusy,callsAtStop=start,callsAfter=Volatile.Read(ref f.Calls)});
}
var pendingHeader=new PendingHeader();using(var ws=OfflineWorkspace.Create(Path.Combine(root,"header"),accountVerifier:new AppleGsaVerifier(s,pendingHeader))){
 var src=ws.StartLocal("self",Input("header",1),true);var j=ws.StartSimulation("self",src.Id,new(){Concurrency=1,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=1,ProxyTimeoutSeconds=10});
 await pendingHeader.Started.Task.WaitAsync(TimeSpan.FromSeconds(6));var w=Stopwatch.StartNew();await Task.Delay(3350);var mid=ws.Get("self",j.Id);
 Print(new{test="claimed_header_in_progress_no_external_io",observedMs=w.ElapsedMilliseconds,stageBudgetSeconds=10,rowDeadlineSeconds=1,mid.State,mid.RowsRecovered,mid.RowsCommitted,mid.ActiveStages});}
var slow=new Slow();using(var ws=OfflineWorkspace.Create(Path.Combine(root,"slow"),accountVerifier:slow)){
 var src=ws.StartLocal("self",Input("slow",2),true);var j=ws.StartSimulation("self",src.Id,new(){Concurrency=2,DelayMs=1,RowDeadlineSeconds=1,ProxyTimeoutSeconds=10,ValidateRowFormat=false});
 await slow.Entered.Task.WaitAsync(TimeSpan.FromSeconds(8));var start=Stopwatch.StartNew();await Task.Delay(3400);
 var mid=ws.Get("self",j.Id);slow.Release.TrySetResult();await Until(()=>ws.Get("self",j.Id).State!="Running");var final=ws.Get("self",j.Id);var row=ws.Page("self",j.Id,"all",1,20).Rows.Single(x=>x.LineNumber==1);
 Print(new{test="one_active_local_stage_within_its_own_budget",rowDeadlineSeconds=1,stageBudgetSeconds=10,stageHeldMs=slow.HeldMs,mid.RowsCommitted,mid.RowsRecovered,activeAtSnapshot=mid.ActiveStages,workerReturned=slow.Returned,final.State,finalRow=row.Status,code=row.BusinessCode});
}
var held=new Slow();using(var ws=OfflineWorkspace.Create(Path.Combine(root,"lock"),accountVerifier:held)){
 var src=ws.StartLocal("self",Input("lock",1),true);var j=ws.StartSimulation("self",src.Id,new(){Concurrency=1,DelayMs=1,ValidateRowFormat=false,ProxyTimeoutSeconds=15});await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
 using var conn=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=ws.HistoryDatabasePath,Pooling=false}.ToString());conn.Open();using var tx=conn.BeginTransaction();
 var pause=Task.Run(()=>ws.Pause("self",j.Id,true));await Task.Delay(400);var get=Task.Run(()=>ws.Get("self",j.Id));await Task.Delay(200);bool got=get.IsCompletedSuccessfully,paused=pause.IsCompletedSuccessfully;tx.Rollback();await pause;await get;ws.Pause("self",j.Id,false);held.Release.TrySetResult();await Until(()=>ws.Get("self",j.Id).State!="Running");Print(new{test="history_sqlite_writer_held",pauseReturnedBeforeRelease=paused,getReturnedBeforeRelease=got,final=ws.Get("self",j.Id).State});
}

var clock=new Manual();var pool=new ExpiringProxyPool(1,60,clock);pool.Merge([new LiveProxyEntry("fixture",1)],pool.Timestamp);using var old=await pool.AcquireAsync();
clock.Advance(50);var view=pool.Snapshot();Print(new{test="soft_cutoff_view",view.State,view.Available,view.Usable,heldValid=old.Valid,heldAllowsNew=old.CanStartAccount});
var c=new Manual();var p=new ExpiringProxyPool(1,60,c);p.Merge([new LiveProxyEntry("withdrawn-fixture",1)],p.Timestamp);using var retained=await p.AcquireAsync();
p.Defer(retained);p.Evict(retained);c.Advance(4);var pv=p.Snapshot();bool issued=false;
try{using var candidate=await p.AcquireAsync(waitForRefill:false);issued=true;}catch(IOException){}
Print(new{test="retired_cooldown_must_not_reissue",pv.Evicted,pv.Available,pv.Usable,newLeaseWasReturned=issued});
JsonElement Case(string name)=>reports.Single(x=>x.GetProperty("test").GetString()==name);
void Check(bool ok,string name){if(!ok)throw new Exception("Policy regression: "+name);}
var stopCase=Case("user_stop_during_persistent_preparation");Check(stopCase.GetProperty("State").GetString()=="Cancelled"&&!stopCase.GetProperty("IsBusy").GetBoolean()&&stopCase.GetProperty("RowsCommitted").GetInt64()==0&&stopCase.GetProperty("callsAtStop").GetInt32()==stopCase.GetProperty("callsAfter").GetInt32(),"pre-admission stop");
var header=Case("claimed_header_in_progress_no_external_io");Check(header.GetProperty("RowsRecovered").GetInt64()==0&&header.GetProperty("RowsCommitted").GetInt64()==0,"headers must be ready before claim");
var active=Case("one_active_local_stage_within_its_own_budget");Check(active.GetProperty("RowsRecovered").GetInt64()==0&&active.GetProperty("finalRow").GetString()=="PasswordCorrect","in-budget result must survive");
var locks=Case("history_sqlite_writer_held");Check(locks.GetProperty("pauseReturnedBeforeRelease").GetBoolean()&&locks.GetProperty("getReturnedBeforeRelease").GetBoolean(),"history lock responsiveness");
Check(view.State!="Ready"&&view.Usable==0&&!old.CanStartAccount&&old.Valid,"soft cutoff view");Check(!issued&&pv.Evicted==1,"deleted reference cannot reinsert itself after cooldown");
Console.WriteLine("PASS RuntimePolicy 6/6; externalRequests=0");

sealed class Down:IAppleHeadersSource{public int Calls;public Task<ApplePublicHeaders> GetAsync(RegisteredDevice? d,CancellationToken ct){ct.ThrowIfCancellationRequested();Interlocked.Increment(ref Calls);throw new IOException("offline fixture");}}
sealed class Slow:IAccountVerifier{
 public TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);public long HeldMs;public string Returned="not returned";
 public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest req,CancellationToken ct){
 if(req.Record.LineNumber==1){await req.Stages!.RunAsync("Local fixture",async t=>{var w=Stopwatch.StartNew();Entered.TrySetResult();await Release.Task.WaitAsync(t);HeldMs=w.ElapsedMilliseconds;},ct);Returned="PasswordCorrect";}
 return new(AccountOutcome.PasswordCorrect);}
}

sealed class PendingHeader:IAppleHeadersSource{
 public TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public async Task<ApplePublicHeaders> GetAsync(RegisteredDevice? device,CancellationToken token){
 Started.TrySetResult();await Task.Delay(Timeout.Infinite,token);throw new InvalidOperationException("unreachable");}
}

sealed class Manual:TimeProvider{long t;public override long TimestampFrequency=>1000;public override long GetTimestamp()=>t;public void Advance(int seconds)=>t+=seconds*1000L;}
