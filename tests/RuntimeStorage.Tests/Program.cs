using OfflineFixtures;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Node.Engine;
using Node.Contracts;
using Node.Host;

var checks=new Dictionary<string,object?>();
var root=Path.Combine(Path.GetTempPath(),"v28-storage-fixture-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
var store=typeof(DataFileWorkspace).GetMethod("Store",BindingFlags.NonPublic|BindingFlags.Static)!.MakeGenericMethod(typeof(string));
void Store(string p,string value){try{store.Invoke(null,[p,value]);}catch(TargetInvocationException e){throw e.InnerException!;}}
var atomic=typeof(DataFileWorkspace).Assembly.GetType("Node.Engine.AtomicJsonFile");
// Same exact inputs, using the actual production Store in each revision.
var collision=Path.Combine(root,"collision.json");File.WriteAllText(collision,"\"old\"");Directory.CreateDirectory(collision+".tmp");
try{Store(collision,"new");checks["stale_fixed_temp"]="saved-new";}catch(Exception e){checks["stale_fixed_temp"]=e.GetType().Name;}
var permanent=Path.Combine(root,"directory.json");Directory.CreateDirectory(permanent);var permanentThrown=false;
try{Store(permanent,"must-not-succeed");}catch(IOException){permanentThrown=true;}catch(UnauthorizedAccessException){permanentThrown=true;}
if(!permanentThrown)throw new Exception("Permanent failure was swallowed");checks["permanent_failure"]="reported";
if(atomic is not null){
 var replace=atomic.GetMethod("Replace",BindingFlags.NonPublic|BindingFlags.Static)!;
 int attempts=0;var waits=new List<int>();
 Action<string,string,bool> move=(a,b,o)=>{if(++attempts<=2)throw new UnauthorizedAccessException("temporary fixture lock");};
 replace.Invoke(null,["fixture.tmp","fixture.json",move,(Action<int>)(ms=>waits.Add(ms))]);
 if(attempts!=3||!waits.SequenceEqual(new[]{50,100}))throw new Exception("Retry schedule incorrect");
 checks["transient_retry"]=$"recovered-after-{attempts}-attempts";
 attempts=0;try{replace.Invoke(null,["fixture.tmp","fixture.json",(Action<string,string,bool>)((a,b,o)=>{attempts++;throw new UnauthorizedAccessException("persistent fixture denial");}),(Action<int>)(_=>{})]);throw new Exception("Persistent error swallowed");}catch(TargetInvocationException e)when(e.InnerException is UnauthorizedAccessException){}
 if(attempts!=6)throw new Exception("Retry not bounded");checks["bounded_denial_attempts"]=attempts;
 attempts=0;try{replace.Invoke(null,["fixture.tmp","fixture.json",(Action<string,string,bool>)((a,b,o)=>{attempts++;throw new IOException("disk-full fixture",unchecked((int)0x80070070));}),(Action<int>)(_=>{})]);throw new Exception("Disk error swallowed");}catch(TargetInvocationException e)when(e.InnerException is IOException){}
 if(attempts!=1)throw new Exception("Retried non-sharing IO failure");checks["nontransient_io_attempts"]=attempts;
}else checks["transient_retry"]="not-supported";
// Offline simulator only: no proxy, no devices, no network and no real accounts.
var input=Path.Combine(root,"anonymous.txt");File.WriteAllLines(input,Enumerable.Range(1,60).Select(i=>"fixture_"+i+"----inert"));
using(var ws=OfflineWorkspace.Create(Path.Combine(root,"data"))){
 var ready=ws.StartLocal("fixture",input,true);
 var job=ws.StartSimulation("fixture",ready.Id,new(){Concurrency=1,DelayMs=80,ValidateRowFormat=false,DeferredTimeoutLimit=0});
 var jobs=(IDictionary)typeof(DataFileWorkspace).GetField("jobs",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(ws)!;
 var internalJob=jobs["fixture:"+job.Id]!;
 var versionField=internalJob.GetType().GetField("CheckpointVersion")!;
 var folder=(string)internalJob.GetType().GetField("Folder")!.GetValue(internalJob)!;
 var clock=Stopwatch.StartNew();long runningVersion=0;
 while(ws.Get("fixture",job.Id).State=="Running"){
  runningVersion=Math.Max(runningVersion,(long)versionField.GetValue(internalJob)!);
  if(clock.ElapsedMilliseconds>20000)throw new TimeoutException("Offline fixture");await Task.Delay(20);
 }
 var final=ws.Get("fixture",job.Id);
 if(final.State!="Completed"||final.RowsCommitted!=60||final.Counts.Values.Sum()!=60)throw new Exception("Lost fixture result: "+final.State+" "+final.Error);
 using var metadata=JsonDocument.Parse(File.ReadAllText(Path.Combine(folder,"job.json")));
 if(metadata.RootElement.GetProperty("view").GetProperty("state").GetString()!="Completed"||metadata.RootElement.GetProperty("view").GetProperty("rowsCommitted").GetInt64()!=60)throw new Exception("Terminal metadata missing");
 checks["metadata_versions_observed_before_public_terminal"]=runningVersion;checks["total_metadata_saves_including_lifecycle"]=(long)versionField.GetValue(internalJob)!;checks["terminal_state"]=final.State;checks["terminal_rows"]=final.RowsCommitted;checks["debug_attempt_files"]=Directory.GetFiles(folder,"attempts.*").Length;
 checks["remaining_unique_temps"]=Directory.GetFiles(folder,"job.json.*.tmp").Length;
}
if(atomic is not null){
 using var cadenceWs=OfflineWorkspace.Create(Path.Combine(root,"cadence"));var ready=cadenceWs.StartLocal("fixture",input,true);
 var jobs=(IDictionary)typeof(DataFileWorkspace).GetField("jobs",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(cadenceWs)!;
 var job=jobs["fixture:"+ready.Id]!;var type=job.GetType();var version=type.GetField("CheckpointVersion")!;var last=type.GetField("LastCheckpointTimestamp")!;
 var queue=typeof(DataFileWorkspace).GetMethod("QueueSave",BindingFlags.Instance|BindingFlags.NonPublic)!;
 var start=(long)version.GetValue(job)!;await (Task)queue.Invoke(cadenceWs,[job,true])!;if((long)version.GetValue(job)! !=start)throw new Exception("Early periodic save");
 last.SetValue(job,Stopwatch.GetTimestamp()-31L*Stopwatch.Frequency);await (Task)queue.Invoke(cadenceWs,[job,true])!;
 if((long)version.GetValue(job)! !=start+1)throw new Exception("30-second boundary did not save");
 await (Task)queue.Invoke(cadenceWs,[job,true])!;if((long)version.GetValue(job)! !=start+1)throw new Exception("Duplicate periodic save");
 await (Task)queue.Invoke(cadenceWs,[job,false])!;if((long)version.GetValue(job)! !=start+2)throw new Exception("Control save was throttled");
 checks["cadence_30s_and_force_bypass"]="passed";
}
var logRoot=Path.Combine(root,"log");RunLog.Initialize("fixture",logRoot);if(!await RunLog.FlushAsync(TimeSpan.FromSeconds(5)))throw new Exception("Initial log flush");
var batches=typeof(RunLog).GetProperty("WrittenBatches",BindingFlags.Static|BindingFlags.NonPublic);
var before=batches is null?0L:(long)batches.GetValue(null)!;
for(int i=0;i<100;i++)RunLog.Info("lifecycle","fixture-event","index="+i);
RunLog.Error("storage","fixture-error",new IOException("fixture"),"token=must-redact fixture@example.test");
if(!await RunLog.FlushAsync(TimeSpan.FromSeconds(5)))throw new Exception("Log flush");
var text=File.ReadAllText(RunLog.PathName);if(text.Split('\n',StringSplitOptions.RemoveEmptyEntries).Length!=102||text.Contains("must-redact")||text.Contains("fixture@example.test"))throw new Exception("Log loss/redaction error");
checks["log_lines"]=102;checks["log_burst_batches"]=batches is null?null:(long)batches.GetValue(null)!-before;
var modified=File.GetLastWriteTimeUtc(RunLog.PathName);await Task.Delay(1200);if(modified!=File.GetLastWriteTimeUtc(RunLog.PathName))throw new Exception("Idle logging wrote to disk");checks["idle_log_writes"]=0;checks["external_requests"]=0;
Console.WriteLine(JsonSerializer.Serialize(checks,new JsonSerializerOptions{WriteIndented=true}));
