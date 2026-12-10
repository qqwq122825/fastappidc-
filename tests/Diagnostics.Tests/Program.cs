using OfflineFixtures;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
using Node.Host;

var root=Path.GetFullPath(args.Length>0?args[0]:Path.Combine(AppContext.BaseDirectory,"../../../../.."));var dir=Path.Combine(Path.GetTempPath(),"stall-probe-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
var input=Path.Combine(dir,"private-name@example.test.txt");await File.WriteAllLinesAsync(input,Enumerable.Range(1,4).Select(i=>$"secret-account-{i}----secret-password"));
var rowGate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var lab=OfflineWorkspace.Create(Path.Combine(dir,"data"),accountVerifier:new GatedVerifier(rowGate));
var ready=lab.StartLocal("self",input,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=4,DelayMs=1,ValidateRowFormat=false,ProxyTimeoutSeconds=20,RowDeadlineSeconds=30});
await Until(()=>lab.Get("self",job.Id).RowsFinished==3);await Task.Delay(150);
var live=lab.Get("self",job.Id);Check(live.RowsCommitted==0&&live.RowsFinished==3,"controlled first-row stall must retain three finished rows");
var builder=WebApplication.CreateSlimBuilder();builder.Logging.ClearProviders();builder.WebHost.UseUrls("http://127.0.0.1:0");await using var app=builder.Build();
app.Use(async(c,next)=>{c.Items["owner"]="self";c.Items["admin"]=c.Request.Headers["X-Test-Admin"]=="yes";await next(c);});
DataFileEndpoints.Map(app,lab,(_,_,_)=>throw new InvalidOperationException());
var blockGate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var blockEntered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
app.MapPost("/files/probe-block",async()=>{blockEntered.TrySetResult();await blockGate.Task;return "released";});
await app.StartAsync();var url=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var http=new HttpClient(){BaseAddress=new Uri(url),Timeout=TimeSpan.FromSeconds(3)};http.DefaultRequestHeaders.Add("X-Test-Admin","yes");
var blocked=http.PostAsync("/files/probe-block",null);await blockEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
var timer=Stopwatch.StartNew();using var response=await http.GetAsync("/diagnostics/stall?id="+job.Id);var ms=timer.ElapsedMilliseconds;var status=(int)response.StatusCode;
JsonElement? diagnostic=null;int? denied=null;
if(status==200)
{
 diagnostic=JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
 var text=diagnostic.Value.GetRawText();Check(!text.Contains("secret-")&&!text.Contains("private-name")&&!text.Contains(input),"diagnostics leaked source credentials/path");
 Check(ms<1000,"diagnostics queued behind file request gate");
 using var nonAdmin=new HttpRequestMessage(HttpMethod.Get,"/diagnostics/stall?id="+job.Id);nonAdmin.Headers.Add("X-Test-Admin","no");using var rejection=await http.SendAsync(nonAdmin);denied=(int)rejection.StatusCode;Check(denied==403,"diagnostics must be admin-only");
}
else Check(status==404,"unexpected diagnostics endpoint error");
Check(status==200,"sampling endpoint missing");
Check(diagnostic!.Value.GetProperty("work").GetProperty("activeRequests")[0].GetProperty("stage").GetString()=="GSA/init","wrong active stage");
Check(diagnostic.Value.GetProperty("work").GetProperty("inFlight").GetInt32()==1,"sampler must read live in-flight count, not last disk commit");
var report=Path.Combine(dir,"real-stall.jsonl");
var captured=await StallDiagnosticCapture.CaptureAsync(report,async ct=>await http.GetFromJsonAsync<StallBackendSnapshot>("/diagnostics/stall?id="+job.Id,ct)??throw new Exception(),()=>Stopwatch.GetTimestamp(),samples:4,intervalMs:800);
Check(captured.Signals.Contains("OrderedCommitBacklog")&&captured.Signals.Contains("ActiveRequest/GSA/init")&&captured.Signals.Contains("FileApiGateHeld"),"held first row/gate not located: "+string.Join(',',captured.Signals));
var reportText=await File.ReadAllTextAsync(report);Check(!reportText.Contains("secret-")&&!reportText.Contains("private-name"),"report contains secrets");
Check(File.ReadLines(report).Count()==6,"header + four flushed samples + summary");
Console.WriteLine("PASS controlled stall located: GSA/init + ordered-commit backlog + file gate; aggregate-only JSONL");
blockGate.TrySetResult();using var unblocked=await blocked;
object? lockSnapshot=null;
var method=typeof(DataFileWorkspace).GetMethod("CaptureStallSnapshot");
if(method is not null)
{
 var sync=typeof(DataFileWorkspace).GetField("sync",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(lab)!;
 var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
 var holder=Task.Run(()=>{lock(sync){entered.TrySetResult();release.Task.GetAwaiter().GetResult();}});await entered.Task;
 try{timer.Restart();lockSnapshot=method.Invoke(lab,["self",job.Id]);Check(timer.ElapsedMilliseconds<300,"snapshot blocked on workspace lock");}finally{release.TrySetResult();await holder;}
}
Check(JsonSerializer.Serialize(lockSnapshot).Contains("WorkspaceLockBusy"),"busy workspace must be explicit");
rowGate.TrySetResult();await Until(()=>lab.Get("self",job.Id).State!="Running");var final=lab.Get("self",job.Id);Check(final.State=="Completed"&&final.RowsCommitted==4,"sampling altered business completion");
var button=Directory.GetFiles(Path.Combine(root,"src/Node.Host"),"LauncherForm*.cs").Any(p=>File.ReadAllText(p).Contains("卡顿采样"));
Console.WriteLine(JsonSerializer.Serialize(new{input="4 synthetic rows; hold GSA/init on row1; hold file API gate; release both",samplingButton=button,diagnosticsHttp=status,adminDeniedHttp=denied,gateBypass=diagnostic,lockSnapshot,baselineStall=new{live.RowsFinished,live.RowsCommitted,live.ResultsAwaitingCommit,live.ActiveStages},final=new{final.State,final.RowsCommitted},externalRequests=0}));
await app.StopAsync();
// The sampler must tolerate a backend that ignores cancellation; late faults are observed.
var timeoutReport=Path.Combine(dir,"timeout.jsonl");
var never=new TaskCompletionSource<StallBackendSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
var timed=await StallDiagnosticCapture.CaptureAsync(timeoutReport,_=>never.Task,()=>Stopwatch.GetTimestamp()-(long)(3*Stopwatch.Frequency),samples:2,intervalMs:50,timeoutMs:70);
Check(timed.Samples==2&&timed.Signals.Contains("BackendTimeout")&&timed.Signals.Contains("UiHeartbeatDelayed"),"bounded timeout/UI heartbeat evidence missing");
never.TrySetException(new IOException("secret-password must never be copied"));
Check(!File.ReadAllText(timeoutReport).Contains("secret-password"),"exception message leaked");
Console.WriteLine("PASS backend ignoring cancellation stays bounded; UI heartbeat delay recorded; no raw exception text");
var runner=new RequestStageRunner(TimeSpan.FromSeconds(1));
var activeGate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var activeTask=runner.RunAsync("secret-password-in-stage",ct=>activeGate.Task.WaitAsync(ct),CancellationToken.None);
Check(runner.CaptureActiveRequests().Single().Stage=="OtherRequest","unknown stage leaked");activeGate.TrySetResult();await activeTask;
Check(runner.CaptureActiveRequests().Count==0,"successful active request leaked");
try{await runner.RunAsync("GSA/init",_=>Task.FromException(new IOException()),CancellationToken.None);}catch(IOException){}
Check(runner.CaptureActiveRequests().Count==0,"failed active request leaked");
var shortRunner=new RequestStageRunner(TimeSpan.FromMilliseconds(40));
try{await shortRunner.RunAsync("GSA/init",ct=>Task.Delay(Timeout.Infinite,ct),CancellationToken.None);}catch(RequestStageTimeoutException){}
Check(shortRunner.CaptureActiveRequests().Count==0,"timeout active request leaked");
using var cancel=new CancellationTokenSource();var cancelTask=runner.RunAsync("GSA/complete",ct=>Task.Delay(Timeout.Infinite,ct),cancel.Token);cancel.Cancel();try{await cancelTask;}catch(OperationCanceledException){}
Check(runner.CaptureActiveRequests().Count==0,"cancelled active request leaked");
Check(runner.CaptureRequestTotals() is {Started:3,Ended:3,Failed:1,Cancelled:1},"request totals incorrect");
Check(shortRunner.CaptureRequestTotals() is {Started:1,Ended:1,TimedOut:1},"timeout totals incorrect");
Console.WriteLine("PASS request tracking cleanup: success, failure, timeout, cancellation; unknown stage redacted; cumulative turnover totals exact");
var turn=0;
var turnover=await StallDiagnosticCapture.CaptureAsync(Path.Combine(dir,"turnover.jsonl"),_=>Task.FromResult(new StallBackendSnapshot
{
    Pid=123,Work=new(){Availability="Available",State="Running",InFlight=1261,Concurrency=3093,Requests=new(100+(turn++),turn)}
}),()=>Stopwatch.GetTimestamp(),samples:3,intervalMs:50);
Check(turnover.Signals.Contains("RequestsTurningOver"),"stable concurrency falsely interpreted as the same stuck requests");
var turnoverRows=File.ReadLines(Path.Combine(dir,"turnover.jsonl")).Select(x=>JsonDocument.Parse(x).RootElement.Clone()).Where(x=>x.GetProperty("kind").GetString()=="sample").ToArray();
Check(turnoverRows.Skip(1).All(x=>x.GetProperty("requestEndedDelta").GetInt64()==1),"turnover delta not retained");
Console.WriteLine("PASS screenshot concurrency1261/3093 remains constant while request-ended delta increments: not all requests are stuck");
var cancelledPath=Path.Combine(dir,"cancelled.jsonl");
var stopped=await StallDiagnosticCapture.CaptureAsync(cancelledPath,_=>Task.FromResult(new StallBackendSnapshot()),()=>Stopwatch.GetTimestamp(),samples:2,intervalMs:50,token:cancel.Token);
Check(stopped.Samples==0&&stopped.Signals.Contains("CaptureCancelled")&&File.ReadLines(cancelledPath).Count()==2,"cancelled report not finalized");
var paused=await StallDiagnosticCapture.CaptureAsync(Path.Combine(dir,"paused.jsonl"),_=>Task.FromResult(new StallBackendSnapshot{Work=new(){Availability="Available",State="Running",Paused=true,ResultsAwaitingCommit=3,UsesProxy=true,UsesDevices=true}}),()=>Stopwatch.GetTimestamp(),samples:4,intervalMs:750);
Check(!paused.Signals.Contains("OrderedCommitBacklog")&&!paused.Signals.Contains("ProxyPoolUnavailable"),"pause misclassified as a stall");
Console.WriteLine("PASS cancelled report finalized; deliberate pause not mislabeled as stall");
Check(!await SlowInventoryCheck(),"slow inventory poll blocks workspace Get and worker publication");
Console.WriteLine("PASS slow device-inventory poll no longer holds workspace-wide lock; zero network requests");
Console.WriteLine("DIAGNOSTICS_TESTS=PASS; externalRequests=0");
static void Check(bool c,string m){if(!c)throw new Exception(m);}
static async Task Until(Func<bool> condition){var sw=Stopwatch.StartNew();while(!condition()){if(sw.ElapsedMilliseconds>8000)throw new Exception("fixture deadline");await Task.Delay(15);}}
static async Task<bool> SlowInventoryCheck()
{
    var dir=Path.Combine(Path.GetTempPath(),"stall-inventory-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
    var path=Path.Combine(dir,"input.txt");File.WriteAllText(path,"fixture----password\n");
    using var registrar=new SlowInventoryRegistrar();using var workspace=OfflineWorkspace.Create(Path.Combine(dir,"data"),registrar);
    var ready=workspace.StartLocal("self",path,true);
    var inventory=Task.Factory.StartNew(()=>workspace.DevicePoolState(),CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
    await registrar.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    var getStarted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var read=Task.Factory.StartNew(()=>{getStarted.TrySetResult();return workspace.Get("self",ready.Id);},CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
    await getStarted.Task;bool blocked;
    try{await Task.Delay(150);blocked=!read.IsCompleted;}
    finally{registrar.Release.Set();await inventory.WaitAsync(TimeSpan.FromSeconds(2));await read.WaitAsync(TimeSpan.FromSeconds(2));}
    return blocked;
}
sealed class SlowInventoryRegistrar:IDeviceRegistrar,IDeviceInventorySource,IDisposable
{
    public TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ManualResetEventSlim Release=new(false);
    public DeviceInventorySnapshot Inventory(){Entered.TrySetResult();if(!Release.Wait(TimeSpan.FromSeconds(3)))throw new Exception("fixture budget");return new(0,0,0,0);}
    public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)=>Task.FromResult(new RegisteredDevice("fixture",DateTimeOffset.UtcNow));
    public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
    public void Dispose()=>Release.Dispose();
}
sealed class GatedVerifier(TaskCompletionSource gate):IAccountVerifier
{
 public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
 {
  if(request.Record.LineNumber==1)await request.Stages!.RunAsync("GSA/init",ct=>gate.Task.WaitAsync(ct),token);
  return new(AccountOutcome.PasswordCorrect);
 }
}
