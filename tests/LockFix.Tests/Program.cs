using OfflineFixtures;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
using Node.Probes;
using Node.Host;

#if LOCK_FIX
const bool fixedBuild=true;
#else
const bool fixedBuild=false;
#endif
var results=new List<object>();
await SaveContention();await HttpGate();await CallbackContention();await LoggingMutex();await DevicePermits();await ProxyWait();await ImportPermits();
#if LOCK_FIX
await CheckpointOrder();await KeyedLifetimes();await SuccessIndexRace();await DurablePrefix();await TerminalAdmission();await DownloadMaintenance();
#endif
var text=JsonSerializer.Serialize(new{label=args[1],fixedBuild,cases=results,allPassed=true,externalRequests=0},new JsonSerializerOptions{WriteIndented=true});File.WriteAllText(args[0],text);Console.WriteLine(text);

async Task SaveContention()
{
 var dir=NewDir();var input=Path.Combine(dir,"rows.txt");File.WriteAllText(input,"fixture----MockOnly\n");var verifier=new HeldVerifier();
 using var lab=OfflineWorkspace.Create(Path.Combine(dir,"data"),accountVerifier:verifier);var ready=lab.StartLocal("self",input,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1,ValidateRowFormat=false});
 await verifier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
 using var blocker=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=lab.HistoryDatabasePath,Pooling=false}.ToString());blocker.Open();using var transaction=blocker.BeginTransaction();
 var pause=Dedicated(()=>lab.Pause("self",job.Id,true));
 try
 {
  await Until(()=>{try{using var d=JsonDocument.Parse(File.ReadAllText(Path.Combine(dir,"data",job.ResultDirectory,"job.json")));return d.RootElement.GetProperty("view").GetProperty("paused").GetBoolean();}catch(IOException){return false;}catch(JsonException){return false;}});
  Check(pause.IsCompleted==fixedBuild,"pause response must not wait on SQLite in fixed build");
  var get=Dedicated(()=>lab.Get("self",job.Id));await Task.Delay(180);var blocked=!get.IsCompleted;var pauseReturnedBeforeDatabaseReleased=pause.IsCompleted;
  var method=typeof(DataFileWorkspace).GetMethod("CaptureStallSnapshot");var snapshot=method?.Invoke(lab,["self",job.Id]);var status=snapshot?.GetType().GetProperty("Availability")?.GetValue(snapshot)?.ToString()??"Unavailable";
  Check(blocked!=fixedBuild,"workspace Get still blocked behind checkpoint writer");
  transaction.Rollback();await pause.WaitAsync(TimeSpan.FromSeconds(4));await get.WaitAsync(TimeSpan.FromSeconds(4));
  results.Add(new{check="checkpoint_save_under_workspace_lock",sqliteWriterHeld=true,taskGetBlocked=blocked,pauseReturnedBeforeDatabaseReleased,diagnostics=status,classification=fixedBuild?"state available while persistence waits":"confirmed baseline contention"});
 }
 finally{try{transaction.Rollback();}catch(InvalidOperationException){}verifier.Release.TrySetResult();}
 if(lab.Get("self",job.Id).State=="Running")lab.Pause("self",job.Id,false);
 await Until(()=>lab.Get("self",job.Id).State!="Running");Check(lab.Get("self",job.Id).RowsCommitted==1,"fixture result not preserved");
}
async Task HttpGate()
{
 var dir=NewDir();var input=Path.Combine(dir,"rows.txt");File.WriteAllText(input,"fixture----MockOnly\n");using var lab=OfflineWorkspace.Create(Path.Combine(dir,"data"));var ready=lab.StartLocal("self",input,true);
 var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
 var builder=WebApplication.CreateSlimBuilder();builder.Logging.ClearProviders();builder.WebHost.UseUrls("http://127.0.0.1:0");await using var app=builder.Build();
 app.Use(async(c,next)=>{c.Items["owner"]="self";c.Items["admin"]=true;await next(c);});
 DataFileEndpoints.Map(app,lab,async(_,_,_)=>{entered.TrySetResult();await release.Task;return ready;});await app.StartAsync();
 var url=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var http=new HttpClient(){BaseAddress=new Uri(url),Timeout=TimeSpan.FromSeconds(5)};
 var start=http.PostAsJsonAsync("/files/"+ready.Id+"/simulate",new FileSimulationRequest{UseProxyFlow=true,Concurrency=1});await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
 var read=http.GetAsync("/files/current");var stop=http.PostAsync("/files/"+ready.Id+"/cancel",null);await Task.Delay(180);
 var readBlocked=!read.IsCompleted;var stopBlocked=!stop.IsCompleted;Check(readBlocked!=fixedBuild&&stopBlocked!=fixedBuild,"refresh/stop still queued behind start callback");
 using var abort=new CancellationTokenSource();var aborted=http.PostAsync("/files/"+ready.Id+"/repeat",null,abort.Token);abort.CancelAfter(35);try{using var ignored=await aborted;throw new Exception("queued request did not cancel");}catch(OperationCanceledException){}
 #if LOCK_FIX
 using(var clear=await http.PostAsJsonAsync("/files/clear",new ClearDataRequest{Confirm=true}))Check((int)clear.StatusCode==409,"maintenance must refuse an active startup/request");
 Check(lab.Get("self",ready.Id).State=="Ready","refused clear changed data");
#endif
 var clock=Stopwatch.StartNew();using var diagnostic=await http.GetAsync("/diagnostics/stall?id="+ready.Id);var diagStatus=(int)diagnostic.StatusCode;var diagElapsed=clock.ElapsedMilliseconds;Check(diagStatus is 200 or 404,"unexpected diagnostic status");
 release.TrySetResult();using var a=await start;using var b=await read;using var c=await stop;Check((fixedBuild?(int)a.StatusCode==409:a.IsSuccessStatusCode)&&b.IsSuccessStatusCode&&c.IsSuccessStatusCode,"gate failed to release or cancelled startup was admitted");using var again=await http.GetAsync("/files/current");Check(again.IsSuccessStatusCode,"gate leaked after cancellation");
 results.Add(new{check="file_api_gate_held_across_start_callback",refreshQueued=readBlocked,stopQueued=stopBlocked,diagnosticsHttp=diagStatus,diagnosticsMs=diagElapsed,queuedCancellationReleased=true,actualProviderCalls=0});await app.StopAsync();
}
async Task CallbackContention()
{
 RunCoordinator? coordinator=null;var worker=new CallbackWorker(()=>coordinator!.Snapshot());using(coordinator=new RunCoordinator(_=>worker))
 {
  coordinator.Start(new ProbeRequest{RunId=Guid.NewGuid().ToString("N"),Count=1,Concurrency=1});await worker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));var watch=Stopwatch.StartNew();await Dedicated(()=>coordinator.Cancel());
  Check(worker.ReadBlocked!=fixedBuild,"cancellation callback still runs under coordinator lock");await Until(()=>coordinator.Snapshot()?.State=="Cancelled");
  results.Add(new{check="run_coordinator_cancel_callbacks_under_monitor",snapshotBlockedDuringCallback=worker.ReadBlocked,cancelMs=watch.ElapsedMilliseconds,classification=fixedBuild?"callback executes outside monitor":"bounded synthetic callback contention"});
 }
}
async Task LoggingMutex()
{
 var dir=NewDir();RunLog.Initialize("lock-audit",Path.Combine(dir,"logs"));
#if LOCK_FIX
 Check(await RunLog.FlushAsync(TimeSpan.FromSeconds(3)),"initial log flush");
#endif
 var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);using var release=new ManualResetEventSlim();
 var owner=Task.Factory.StartNew(()=>{using var mutex=new Mutex(false,"Local\\NodeController.RunLog");mutex.WaitOne();entered.TrySetResult();try{release.Wait(TimeSpan.FromSeconds(5));}finally{mutex.ReleaseMutex();}},CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
 await entered.Task;var watch=Stopwatch.StartNew();try{await Dedicated(()=>{RunLog.Info("audit","held-mutex");return true;});}finally{release.Set();await owner;}
 Check(fixedBuild?watch.ElapsedMilliseconds<500:watch.ElapsedMilliseconds>=1500,"logger still blocks caller on named mutex");
#if LOCK_FIX
 Check(await RunLog.FlushAsync(TimeSpan.FromSeconds(3)),"queued log did not drain after releasing mutex");
 Check(File.ReadAllText(RunLog.PathName).Contains("held-mutex"),"queued log missing");
#endif
 results.Add(new{check="synchronous_logging_mutex",elapsedMs=watch.ElapsedMilliseconds,mutexWaitBudgetSeconds=2,classification=fixedBuild?"caller only queues; disk/mutex wait is on background writer":"caller waits for named mutex"});
}
async Task DevicePermits()
{
 var registrar=new FailingRegistrar();var pool=new DevicePool(registrar,TimeSpan.Zero);pool.Configure(1,TimeSpan.Zero);var request=new DeviceRegistrationRequest("self","fixture",0);
 try{await pool.RentAsync(request,10,CancellationToken.None);throw new Exception("expected registration failure");}catch(IOException){}
 var first=await pool.RentAsync(request,10,CancellationToken.None);using var cancel=new CancellationTokenSource(35);try{await pool.RentAsync(request,10,cancel.Token);throw new Exception("expected cancelled permit wait");}catch(OperationCanceledException){}
 await first.DisposeAsync();await using(var second=await pool.RentAsync(request,10,CancellationToken.None)){}
 var snapshot=pool.Snapshot();Check(snapshot.Leased==0&&snapshot.Registering==0&&snapshot.Idle==1,"device permits leaked");results.Add(new{check="device_permits_failure_cancel_dispose",passed=true,leased=snapshot.Leased,registering=snapshot.Registering,idle=snapshot.Idle});
}
async Task ProxyWait()
{
 var pool=new ExpiringProxyPool(2,60);using var cancel=new CancellationTokenSource(35);try{await pool.AcquireAsync(cancel.Token);throw new Exception("expected cancelled empty-pool wait");}catch(OperationCanceledException){}
 pool.Merge([new LiveProxyEntry("127.0.0.1:12345",1)],pool.Timestamp);var leases=await Task.WhenAll(Enumerable.Range(0,32).Select(_=>pool.AcquireAsync().AsTask()));Check(leases.Length==32,"IP lease unexpectedly serializes concurrency");foreach(var lease in leases)lease.Dispose();
 results.Add(new{check="proxy_wait_cancel_and_shared_leases",passed=true,leasesFromOneEntry=32,available=pool.Snapshot().Available});
}
async Task ImportPermits()
{
 using var pool=new ProxyPoolService(new WaitingHandler());using var cancel=new CancellationTokenSource(40);var first=await pool.ImportAsync(new ProxyPoolImportRequest{SourceUrl="https://fixture.invalid/proxies"},cancel.Token);
 var second=await pool.ImportAsync(new ProxyPoolImportRequest{Text="127.0.0.1:12345"},CancellationToken.None);Check(first.Outcome=="FetchFailed"&&second.Outcome=="Imported","import gate leaked after cancellation");
 results.Add(new{check="proxy_import_cancel_releases_gate",passed=true,first=first.Outcome,second=second.Outcome,actualProviderCalls=0});
}
#if LOCK_FIX
async Task CheckpointOrder()
{
 var written=new List<string>();using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
 var writer=new OrderedCheckpointWriter<string>(value=>{if(value=="newer"){entered.Set();release.Wait(TimeSpan.FromSeconds(3));}lock(written)written.Add(value);},_=>{});
 var newer=writer.Submit(2,"newer");Check(entered.Wait(TimeSpan.FromSeconds(2)),"writer not started");var older=writer.Submit(1,"older");release.Set();await Task.WhenAll(newer,older);await writer.WhenIdle();
 Check(written.SequenceEqual(new[]{"newer"}),"older checkpoint overwrote newer version");
 var failures=0;var failed=new OrderedCheckpointWriter<string>(value=>{if(value=="fail")throw new IOException("fixture");written.Add(value);},_=>Interlocked.Increment(ref failures));
 try{await failed.Submit(1,"fail");throw new Exception("failed persistence silently acknowledged");}catch(IOException){}
 await failed.Submit(2,"recovered");await failed.WhenIdle();Check(failures==1&&written.Last()=="recovered","writer did not propagate/recover failure");
 results.Add(new{check="ordered_checkpoint_version_and_faults",passed=true,olderSnapshotSkipped=true,writeFailurePropagated=true});
}
async Task KeyedLifetimes()
{
 var keyed=new KeyedAsyncGate();
 for(var i=0;i<1000;i++)using(await keyed.EnterAsync("slot-"+i,CancellationToken.None)){}
 Check(keyed.Count==0,"idle async gates retained");
 using(var held=await keyed.EnterAsync("same",CancellationToken.None))
 {
  using var stop=new CancellationTokenSource(25);try{using var unexpected=await keyed.EnterAsync("same",stop.Token);throw new Exception("expected cancellation");}catch(OperationCanceledException){}
  Check(keyed.Count==1,"cancelled waiter dropped the active gate");using var other=await keyed.EnterAsync("different",CancellationToken.None);
 }
 Check(keyed.Count==0,"async gate refcounts leaked");
 var active=0;var peak=0;
 await Task.WhenAll(Enumerable.Range(0,40).Select(async _=>{using var gate=await keyed.EnterAsync("one",CancellationToken.None);peak=Math.Max(peak,Interlocked.Increment(ref active));await Task.Delay(1);Interlocked.Decrement(ref active);}));
 Check(peak==1&&keyed.Count==0,"same slot entered concurrently or gate leaked");
 var store=new Node.Engine.Apple.AppleDeviceStateStore(Path.Combine(NewDir(),"devices"));var slots=(KeyedMonitor)typeof(Node.Engine.Apple.AppleDeviceStateStore).GetField("slotGates",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(store)!;
 var slotEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);using var release=new ManualResetEventSlim();
 var holder=Dedicated(()=>{using var gate=slots.Enter("slot-1");slotEntered.TrySetResult();release.Wait(TimeSpan.FromSeconds(3));return true;});await slotEntered.Task;
 try{var different=Dedicated(()=>store.LoadOrCreate("slot-2"));await different.WaitAsync(TimeSpan.FromSeconds(1));}finally{release.Set();await holder;}
 var id=store.LoadOrCreate("slot-1");store.Save("slot-1",id);Check(store.LoadOrCreate("slot-1").DeviceId==id.DeviceId,"identity persistence changed");
 results.Add(new{check="keyed_gate_reclamation_and_cross_slot_independence",passed=true,keysReclaimed=1000,sameSlotPeak=peak});
}
async Task SuccessIndexRace()
{
 var index=new AccountSuccessIndex(Path.Combine(NewDir(),"success.sqlite"),cacheCapacity:1);
 try
 {
  var keys=Enumerable.Range(0,20).Select(i=>AccountSuccessIndex.Key(System.Text.Encoding.UTF8.GetBytes("fixture"+i+"----mock"),false)!.Value).ToArray();
  await Task.WhenAll(Enumerable.Range(1,300).Select(async i=>{foreach(var key in keys)await index.MarkSucceededAsync(key,i,CancellationToken.None);}));
  await index.CompleteAsync();Check(index.SucceededAccounts==20,"dedup race changed succeeded account total");foreach(var key in keys)Check(index.FindSuccess(key)==1,"earliest successful row changed");
  results.Add(new{check="success_index_concurrent_dedup_after_lock_order_change",passed=true,distinctAccounts=20,concurrentWaves=300,earliestRow=1});
 }
 finally{await index.DisposeAsync();}
}
async Task DurablePrefix()
{
 var dir=NewDir();var input=Path.Combine(dir,"rows.txt");File.WriteAllLines(input,Enumerable.Range(1,4).Select(i=>"fixture"+i+"----mock"));var verifier=new FirstHeldVerifier();
 using var lab=OfflineWorkspace.Create(Path.Combine(dir,"data"),accountVerifier:verifier);var ready=lab.StartLocal("self",input,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=4,DelayMs=1,ValidateRowFormat=false,ProxyTimeoutSeconds=20});
 await Until(()=>lab.Get("self",job.Id).RowsFinished==3);lab.Pause("self",job.Id,true);
 var manifest=Path.Combine(dir,"data",job.ResultDirectory,"job.json");
 await Until(()=>{try{using var d=JsonDocument.Parse(File.ReadAllText(manifest));return d.RootElement.GetProperty("view").GetProperty("paused").GetBoolean();}catch(IOException){return false;}catch(JsonException){return false;}});
 using(var document=JsonDocument.Parse(File.ReadAllText(manifest)))
 {
  var view=document.RootElement.GetProperty("view");Check(view.GetProperty("rowsCommitted").GetInt64()==0&&view.GetProperty("counts").EnumerateObject().Sum(x=>x.Value.GetInt64())==0,"checkpoint persisted live counts beyond durable prefix");
 }
 Check(lab.Get("self",job.Id).Counts.Values.Sum()==3,"live returned counts were changed");
 using(var reopened=OfflineWorkspace.Create(Path.Combine(dir,"data")))Check(reopened.Get("self",job.Id).State=="Interrupted","bounded checkpoint could not reopen");
 verifier.Release.TrySetResult();lab.Pause("self",job.Id,false);await Until(()=>lab.Get("self",job.Id).State!="Running");Check(lab.Get("self",job.Id).RowsCommitted==4&&lab.Get("self",job.Id).Counts["PasswordCorrect"]==4,"business outcomes changed while draining checkpoint");
 results.Add(new{check="checkpoint_durable_prefix_and_reopen",passed=true,liveReturnedBeforeFirstRow=3,durablePrefixBeforeFirstRow=0,finalRows=4});
}
async Task TerminalAdmission()
{
 var dir=NewDir();var input=Path.Combine(dir,"rows.txt");File.WriteAllLines(input,Enumerable.Range(1,4).Select(i=>"fixture"+i+"----mock"));var verifier=new FirstHeldVerifier();using var lab=OfflineWorkspace.Create(Path.Combine(dir,"data"),accountVerifier:verifier);
 var ready=lab.StartLocal("self",input,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=4,DelayMs=1,ValidateRowFormat=false});await Until(()=>lab.Get("self",job.Id).RowsFinished==3&&lab.Get("self",job.Id).CurrentRowsPerSecond>0);var heldRate=lab.Get("self",job.Id).CurrentRowsPerSecond;
 using var connection=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=lab.HistoryDatabasePath,Pooling=false}.ToString());connection.Open();using var transaction=connection.BeginTransaction();
 try
 {
  verifier.Release.TrySetResult();var path=Path.Combine(dir,"data",job.ResultDirectory,"job.json");
  await Until(()=>{try{using var document=JsonDocument.Parse(File.ReadAllText(path));return document.RootElement.GetProperty("view").GetProperty("state").GetString()=="Completed";}catch(IOException){return false;}catch(JsonException){return false;}});
  Check(lab.Get("self",job.Id).State=="Running"&&lab.IsBusy,"terminal became visible before its durable acknowledgement/admission release");
  Check(lab.Get("self",job.Id).CurrentRowsPerSecond==heldRate,"finalizing changed current speed without a new sample");
  var live=lab.Page("self",job.Id,"all",1,100);Check(live.Rows.Count==4&&live.Rows.All(row=>row.Status=="PasswordCorrect"),"finalizing preview recursed or lost the returned cache");
  Check(lab.Cancel("self",job.Id).State=="Running","cancel exposed a premature terminal state");
 }
 finally{transaction.Rollback();}
 await Until(()=>lab.Get("self",job.Id).State=="Completed");Check(!lab.IsBusy,"terminal is visible but next-task gate is still held");
 var second=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1,ValidateRowFormat=false});await Until(()=>lab.Get("self",second.Id).State=="Completed");
 Check(lab.Get("self",second.Id).RowsCommitted==4,"immediate next task failed");
 results.Add(new{check="terminal_ack_admission_and_preview_atomicity",passed=true,prematureTerminalPrevented=true,nextTaskStarted=true});
}
async Task DownloadMaintenance()
{
 var dir=NewDir();var input=Path.Combine(dir,"rows.txt");File.WriteAllText(input,"fixture----mock\n");using var lab=OfflineWorkspace.Create(Path.Combine(dir,"data"));var ready=lab.StartLocal("self",input,true);
 var builder=WebApplication.CreateSlimBuilder();builder.Logging.ClearProviders();builder.WebHost.UseUrls("http://127.0.0.1:0");await using var app=builder.Build();app.Use(async(c,next)=>{c.Items["owner"]="self";c.Items["admin"]=true;await next(c);});
 DataFileEndpoints.Map(app,lab,(_,_,_)=>Task.FromResult(ready));var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
 app.MapGet("/file-download/slow-fixture",async(HttpContext context)=>{await context.Response.WriteAsync("fixture");await context.Response.Body.FlushAsync();entered.TrySetResult();await release.Task;});await app.StartAsync();
 var url=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var client=new HttpClient(){BaseAddress=new Uri(url),Timeout=TimeSpan.FromSeconds(3)};
 using var download=await client.GetAsync("/file-download/slow-fixture",HttpCompletionOption.ResponseHeadersRead);await entered.Task;
 try
 {
  using var clear=await client.PostAsJsonAsync("/files/clear",new ClearDataRequest{Confirm=true});Check((int)clear.StatusCode==409,"active download allowed destructive maintenance");
  using var current=await client.GetAsync("/files/current");Check(current.IsSuccessStatusCode&&File.Exists(input),"download blocked status or removed source");
 }
 finally{release.TrySetResult();await download.Content.ReadAsStringAsync();}
 // Wait for server lifecycle-finally to leave before the explicitly confirmed cleanup.
 HttpResponseMessage? cleared=null;for(var i=0;i<30;i++){cleared?.Dispose();cleared=await client.PostAsJsonAsync("/files/clear",new ClearDataRequest{Confirm=true});if(cleared.IsSuccessStatusCode)break;await Task.Delay(10);}
 using(cleared){Check(cleared!.IsSuccessStatusCode&&File.Exists(input)&&lab.Current("self")==null,"cleanup did not recover after download; external source must remain");}
 await app.StopAsync();results.Add(new{check="download_lifecycle_excludes_maintenance_not_status",passed=true,clearWhileDownloadHttp=409,clearAfterDownloadHttp=200,externalSourcePreserved=true});
}
#endif
static string NewDir(){var p=Path.Combine(Path.GetTempPath(),"lock-audit-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(p);return p;}
static Task<T> Dedicated<T>(Func<T> f)=>Task.Factory.StartNew(f,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
static void Check(bool condition,string message){if(!condition)throw new Exception(message);}
static async Task Until(Func<bool> condition){var timer=Stopwatch.StartNew();while(!condition()){if(timer.ElapsedMilliseconds>6000)throw new Exception("fixture deadline");await Task.Delay(10);}}
sealed class HeldVerifier:IAccountVerifier
{
 public TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token){Entered.TrySetResult();await Release.Task.WaitAsync(token);return new(AccountOutcome.PasswordCorrect);}
}
sealed class FailingRegistrar:IDeviceRegistrar
{
 private int attempts;
 public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)=>Interlocked.Increment(ref attempts)==1?Task.FromException<RegisteredDevice>(new IOException("fixture")):Task.FromResult(new RegisteredDevice("fixture-device",DateTimeOffset.UtcNow));
 public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
}
sealed class WaitingHandler:HttpMessageHandler
{
 protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token){await Task.Delay(Timeout.Infinite,token);return new HttpResponseMessage();}
}
sealed class CallbackWorker(Func<RunSnapshot?> read):IWorkExecutor
{
 public TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);public bool ReadBlocked;
 public async Task<WorkExecutionResult> ExecuteAsync(int index,CancellationToken token)
 {
  using var registration=token.Register(()=>{var snapshot=Task.Factory.StartNew(read,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);ReadBlocked=!snapshot.Wait(180);});
  Entered.TrySetResult();await Task.Delay(Timeout.Infinite,token);return new();
 }
 public void Dispose(){}
}

sealed class FirstHeldVerifier:IAccountVerifier
{
 public TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token){if(request.Record.LineNumber==1)await Release.Task.WaitAsync(token);return new(AccountOutcome.PasswordCorrect);}
}
