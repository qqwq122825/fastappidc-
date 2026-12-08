using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
using Node.Host;

var evidence=new List<object>();var dir=Path.Combine(Path.GetTempPath(),"diagnostic-v14-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
var input=Path.Combine(dir,"private-name@example.test.txt");File.WriteAllLines(input,Enumerable.Range(1,4).Select(i=>$"secret-account-{i}----secret-password"));
var verifier=new HeldVerifier();using var lab=new DataFileWorkspace(Path.Combine(dir,"data"),accountVerifier:verifier);var ready=lab.StartLocal("self",input,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=4,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=30});
await Until(()=>lab.Get("self",job.Id).RowsFinished==3);
var work=lab.CaptureSidebandSnapshot(job.Id);Check(work.Availability=="SidebandAggregate"&&work.OrderedCommit is {NextPhysicalRow:1,HeadClaimed:true,HeadReturned:false,WaitingResults:3,ActualRowsWritten:0,RowDeadlineSeconds:30},"ordered head aggregates incorrect");
evidence.Add(new{check="ordered_head_waiting_three_results",passed=true});
var diagnostics=Path.Combine(dir,"diagnostics");using var writer=new StallSidebandWriter(diagnostics,lab);StallSidebandWriter.Request(diagnostics,Environment.ProcessId,job.Id);
await Until(()=>StallSidebandWriter.Read(diagnostics,Environment.ProcessId,job.Id)?.Frame.ObservationIntervalMs>=250);
var frame=StallSidebandWriter.Read(diagnostics,Environment.ProcessId,job.Id)!;Check(frame.Fresh&&frame.Frame.ProcessCpuPercent is >=0 and <=100&&frame.Frame.GcPauseDeltaMs>=0,"CPU/GC interval data invalid");
Check(OperatingSystem.IsWindows()||frame.Frame.MachineCpuPercent is null,"non-Windows total CPU must be unknown");
Check(StallSidebandWriter.Read(diagnostics,Environment.ProcessId+1,job.Id) is null&&StallSidebandWriter.Read(diagnostics,Environment.ProcessId,"other") is null,"sideband PID/task mismatch accepted");
evidence.Add(new{check="independent_cpu_gc_and_frame_correlation",frame.Frame.ObservationIntervalMs,frame.Frame.ProcessCpuPercent,frame.Frame.MachineCpuPercent,passed=true});
File.Delete(Path.Combine(diagnostics,"sideband-request.json"));await Task.Delay(650);var restarted=DateTimeOffset.UtcNow;StallSidebandWriter.Request(diagnostics,Environment.ProcessId,job.Id);
await Until(()=>StallSidebandWriter.Read(diagnostics,Environment.ProcessId,job.Id)?.Frame.Utc>restarted);
var restartedFrame=StallSidebandWriter.Read(diagnostics,Environment.ProcessId,job.Id)!;Check(restartedFrame.Frame.ObservationIntervalMs==0&&restartedFrame.Frame.ProcessCpuPercent is null&&restartedFrame.Frame.MachineCpuPercent is null,"sampling sessions averaged CPU across idle gap");
evidence.Add(new{check="new_sampling_session_resets_cpu_interval",passed=true});
await Until(()=>StallSidebandWriter.Read(diagnostics,Environment.ProcessId,job.Id)?.Frame.ObservationIntervalMs>=250);
var sync=typeof(DataFileWorkspace).GetField("sync",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(lab)!;var observation=typeof(DataFileWorkspace).GetField("workspaceLock",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(lab)!;var observe=observation.GetType().GetMethod("Observe",BindingFlags.Instance|BindingFlags.NonPublic)!;
using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
var holder=Task.Factory.StartNew(()=>{using var scope=(IDisposable)observe.Invoke(observation,[sync,"Fixture.HeldWorkspace"])!;entered.Set();release.Wait(TimeSpan.FromSeconds(8));},CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
Check(await Task.Run(()=>entered.Wait(2000)),"held monitor not reached");
try
{
 await Until(()=>StallSidebandWriter.Read(diagnostics,Environment.ProcessId,job.Id)?.Frame.Work.WorkspaceLock?.CurrentSite=="Fixture.HeldWorkspace");
 var watch=Stopwatch.StartNew();var snapshot=lab.CaptureSidebandSnapshot(job.Id);Check(watch.ElapsedMilliseconds<250&&snapshot.OrderedCommit?.WaitingResults==3&&snapshot.WorkspaceLock?.CurrentSite=="Fixture.HeldWorkspace","sideband waited on workspace monitor");
 var report=Path.Combine(dir,"all-timeouts.jsonl");var never=new TaskCompletionSource<StallBackendSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
 var captured=await StallDiagnosticCapture.CaptureAsync(report,_=>never.Task,()=>Stopwatch.GetTimestamp(),samples:3,intervalMs:50,timeoutMs:70,sideband:()=>StallSidebandWriter.Read(diagnostics,Environment.ProcessId,job.Id));
 var samples=File.ReadLines(report).Select(x=>JsonDocument.Parse(x).RootElement.Clone()).Where(x=>x.GetProperty("kind").GetString()=="sample").ToArray();
 Check(samples.Length==3&&samples.All(x=>x.GetProperty("error").GetString()=="BackendTimeout"&&x.GetProperty("backend").ValueKind==JsonValueKind.Null&&x.GetProperty("sideband").GetProperty("fresh").GetBoolean()),"all-timeout capture lost sideband evidence or falsely marked backend successful");
 Privacy(File.ReadAllText(report));Check(captured.Signals.Contains("SidebandAvailable"),"sideband signal missing");
 evidence.Add(new{check="all_http_timeouts_still_capture_locked_site_head_and_cpu",samples=3,passed=true});
}
finally{release.Set();await holder;}
// A stale frame must be labelled stale, and machine errors may not become business errors.
var stale=frame with{Fresh=false,AgeMs=9999};var stalePath=Path.Combine(dir,"stale.jsonl");var staleCapture=await StallDiagnosticCapture.CaptureAsync(stalePath,_=>Task.FromResult(new StallBackendSnapshot()),()=>Stopwatch.GetTimestamp(),samples:1,intervalMs:50,sideband:()=>stale);Check(staleCapture.Signals.Contains("SidebandStale"),"stale frame not labelled");
evidence.Add(new{check="stale_frame_labelled",passed=true});
var builder=WebApplication.CreateSlimBuilder();builder.Logging.ClearProviders();builder.WebHost.UseUrls("http://127.0.0.1:0");await using var app=builder.Build();app.Use(async(c,next)=>{c.Items["owner"]="self";c.Items["admin"]=true;await next(c);});DataFileEndpoints.Map(app,lab,(_,_,_)=>Task.FromResult(ready));await app.StartAsync();
var url=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var http=new HttpClient(){BaseAddress=new Uri(url)};using var poll=new HttpRequestMessage(HttpMethod.Get,"/files/current");poll.Headers.Add("X-Node-Client","web");poll.Headers.Add("X-Node-UI-Poll-Ms","6000");poll.Headers.Add("X-Node-UI-Render-Age-Ms","6500");using var response=await http.SendAsync(poll);response.EnsureSuccessStatusCode();
var backend=await http.GetFromJsonAsync<StallBackendSnapshot>("/diagnostics/stall?id="+job.Id);Check(backend is {ProcessProbeMs:>=0,WorkProbeMs:>=0,HandlerMs:>=0,StatusPoll:{Completed:>=1,PreviousWebRoundTripMs:6000,PreviousWebRenderAgeMs:6500}}&&backend.BuildVersion.Length>0,"status API stage/web timing missing");Privacy(JsonSerializer.Serialize(backend));
evidence.Add(new{check="web_poll_and_backend_subphase_timings",passed=true});await app.StopAsync();
// v30 removed the history SQLite writer: the only ordered writer left is the job.json
// metadata checkpoint. The sideband must never invent a history wait, and sampling the
// paused job must not change business result counts.
var historyPhases=new List<string>();var metadataWrites=0L;var historyWrites=0L;
try
{
 lab.Pause("self",job.Id,true);
 for(var i=0;i<6;i++)
 {
  var sample=lab.CaptureSidebandSnapshot(job.Id);var persistence=sample.OrderedCommit?.CheckpointPersistence;Check(persistence is not null,"sideband lost the checkpoint persistence sample");
  Check(!persistence!.HistoryActive&&persistence.HistoryWrites==0&&persistence.Phase is "MetadataFile" or "Idle","removed history checkpoint channel still reported");
  Check(sample.OrderedCommit is {NextPhysicalRow:1,ActualRowsWritten:0}&&sample.RowsFinished==3,"checkpoint sampling changed business result counts");
  historyPhases.Add(persistence.Phase);metadataWrites=Math.Max(metadataWrites,persistence.MetadataWrites);historyWrites=Math.Max(historyWrites,persistence.HistoryWrites);await Task.Delay(20);
 }
 Check(historyPhases.All(p=>p!="HistorySqlite"),"history sqlite phase still reported");
 evidence.Add(new{check="history_channel_removed",phases=historyPhases.Distinct().ToArray(),metadataWrites,historyWrites,passed=true});
}
finally{lab.Pause("self",job.Id,false);}
verifier.Release.TrySetResult();await Until(()=>lab.Get("self",job.Id).State!="Running");var final=lab.Get("self",job.Id);Check(final.State=="Completed"&&final.RowsCommitted==4&&final.Counts["PasswordCorrect"]==4&&final.RowsRecovered==0,"diagnostics changed verification outcomes");
evidence.Add(new{check="original_verification_outcomes_preserved",final.RowsCommitted,final.RowsRecovered,passed=true});
var finalSideband=lab.CaptureSidebandSnapshot(job.Id);Check(finalSideband.OrderedCommit!.Timings.Any(t=>t.Phase=="WriteOrderedRow"&&t.Completed==4)&&finalSideband.OrderedCommit.Timings.Any(t=>t.Phase=="CheckpointSave"&&t.Completed>0),"phase timing completions missing");
evidence.Add(new{check="write_flush_checkpoint_timings_completed",passed=true});
var text=JsonSerializer.Serialize(new{allPassed=true,cases=evidence,externalRequests=0},new JsonSerializerOptions{WriteIndented=true});if(args.Length>0)File.WriteAllText(args[0],text);Console.WriteLine(text);
void Privacy(string text)=>Check(!text.Contains("secret-account")&&!text.Contains("secret-password")&&!text.Contains("private-name")&&!text.Contains(input),"diagnostic privacy violation");
void Check(bool ok,string message){if(!ok)throw new Exception(message);}
async Task Until(Func<bool> f){var t=Stopwatch.StartNew();while(!f()){if(t.ElapsedMilliseconds>6000)throw new TimeoutException("fixture condition");await Task.Delay(15);}}
sealed class HeldVerifier:IAccountVerifier
{
 public TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token){if(request.Record.LineNumber==1)await Release.Task.WaitAsync(token);return new(AccountOutcome.PasswordCorrect);}
}
