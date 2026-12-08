using Node.Engine;
using Node.Engine.Verification;
using Node.Contracts;
using System.Reflection;
using System.Security.Cryptography;
var root=Path.Combine(Path.GetTempPath(),"storage-probe-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
var storeType=typeof(DataFileWorkspace).Assembly.GetType("Node.Engine.Verification.VerificationEvidenceStore")!;
var append=storeType.GetMethod("Append")!;var attach=storeType.GetMethod("Attach")!;
IDisposable Store(string dir,bool resume,bool debug)=>(IDisposable)Activator.CreateInstance(storeType,dir,resume,debug)!;
VerificationEvidence Evidence(int n)=>new(503,"FIXTURE_"+n,"未执行",$"case-{n}:"+new string('测',300),"detail:"+new string('错',300),true);
bool bounded=true;
try {
 foreach(var debug in new[]{false,true}){
  var dir=Path.Combine(root,debug?"debug-evidence":"normal-evidence");Directory.CreateDirectory(dir);
  using(var store=Store(dir,false,debug))for(var i=0;i<12000;i++)append.Invoke(store,[Evidence(i)]);
  var bytes=new FileInfo(Path.Combine(dir,"evidence.jsonl")).Length;var index=new FileInfo(Path.Combine(dir,"evidence.idx")).Length;
  var rows=new List<DataFileRow>{new(){LineNumber=1,Status="Other"},new(){LineNumber=12000,Status="Other"}};attach.Invoke(null,[dir,rows]);
  var limited=rows[1].BusinessCode=="NORMAL_DETAIL_LIMIT";
  Console.WriteLine($"UNIQUE debug={debug} rows=12000 evidence={bytes} index={index} lastLimited={limited} proseStored={rows[0].Reason.Length>0||rows[0].TimeoutDetail.Length>0}");
  if(index!=12000*8)throw new Exception("index mismatch");
  if(debug){if(rows[1].Reason!=Evidence(11999).Reason||limited)throw new Exception("debug detail lost");}
  else if(bounded&&(bytes>8*1024*1024||rows[0].Reason!=""||rows[0].TimeoutDetail!=""||rows[0].BusinessCode!="FIXTURE_0"))throw new Exception("normal limit/readback failed");
  using(var resumed=Store(dir,true,debug))append.Invoke(resumed,[Evidence(12000)]);
  var resumedSize=new FileInfo(Path.Combine(dir,"evidence.jsonl")).Length;
  Console.WriteLine($"RESUME debug={debug} evidence={resumedSize}");
  if(bounded&&!debug&&resumedSize>8*1024*1024)throw new Exception("normal resume exceeded budget");
 }
 var budget=Path.Combine(root,"budget");Directory.CreateDirectory(budget);
 using(var store=Store(budget,false,false))for(var i=0;i<12000;i++)append.Invoke(store,[new VerificationEvidence(503,"CODE_"+i+new string('码',90),new string('复',64),IsSimulated:true)]);
 var budgetBytes=new FileInfo(Path.Combine(budget,"evidence.jsonl")).Length;var cappedRows=new List<DataFileRow>{new(){LineNumber=12000,Status="Other"}};attach.Invoke(null,[budget,cappedRows]);
 using(var resumed=Store(budget,true,false))append.Invoke(resumed,[Evidence(20000)]);
 var resumedBudgetBytes=new FileInfo(Path.Combine(budget,"evidence.jsonl")).Length;
 Console.WriteLine($"BUDGET rows=12000 evidence={budgetBytes} lastLimited={cappedRows[0].BusinessCode=="NORMAL_DETAIL_LIMIT"} resumed={resumedBudgetBytes}");
 if(bounded&&(budgetBytes>8*1024*1024||cappedRows[0].BusinessCode!="NORMAL_DETAIL_LIMIT"||resumedBudgetBytes!=budgetBytes))throw new Exception("bounded necessary-metadata overflow failed");
 var repeat=Path.Combine(root,"repeat");Directory.CreateDirectory(repeat);
 using(var store=Store(repeat,false,false))for(var i=0;i<10000;i++)append.Invoke(store,[new VerificationEvidence(200,"CODE_"+(i%257),Reason:"same repeated synthetic message",IsSimulated:true)]);
 Console.WriteLine($"REPEATED257 rows=10000 evidence={new FileInfo(Path.Combine(repeat,"evidence.jsonl")).Length}");
 foreach(var debug in new[]{false,true}) {
  var folder=Path.Combine(root,debug?"debug-workspace":"normal-workspace");Directory.CreateDirectory(folder);var source=Path.Combine(folder,"synthetic.txt");await File.WriteAllLinesAsync(source,Enumerable.Range(0,1000).Select(i=>$"fixture{i}@example.test----MockOnly{i}"));var hash=SHA256.HashData(await File.ReadAllBytesAsync(source));var data=Path.Combine(folder,"data");string resultFolder;string id;
  using(var lab=new DataFileWorkspace(data)){
   var ready=lab.StartLocal("self",source,true);var job=lab.StartSimulation("self",ready.Id,new(){DebugMode=debug,UseDevicePool=true,DeviceMaxUses=100,DeviceCooldownSeconds=0,Concurrency=4,DelayMs=1,ValidateRowFormat=false});id=job.Id;var deadline=DateTime.UtcNow.AddSeconds(30);
   while(job.State=="Running"){if(DateTime.UtcNow>deadline)throw new Exception("deadline");await Task.Delay(20);job=lab.Get("self",id);}
   if(job.State!="Completed"||job.RowsCommitted!=1000)throw new Exception(job.Error);
   resultFolder=Path.Combine(data,job.ResultDirectory);
   foreach(var name in new[]{"rows.bin","devices.idx","evidence.idx","verification-ms.idx","srp-compute-us.idx"})Console.WriteLine($"FILE debug={debug} {name}={new FileInfo(Path.Combine(resultFolder,name)).Length}");
   foreach(var name in new[]{"evidence.jsonl","attempts.jsonl","attempts.idx"}){var fp=Path.Combine(resultFolder,name);Console.WriteLine($"DETAIL debug={debug} {name}={(File.Exists(fp)?new FileInfo(fp).Length:0)}");}
   Console.WriteLine($"WORKSPACE debug={debug} rows={job.RowsCommitted} fixedIndex={job.ResultIndexBytes} traceExists={File.Exists(Path.Combine(resultFolder,"attempts.jsonl"))} traceRecords={job.DebugAttemptsWritten}");
   if(job.ResultIndexBytes!=1000*68||(!debug&&File.Exists(Path.Combine(resultFolder,"attempts.jsonl"))))throw new Exception("normal log or fixed index regression");
   if(bounded&&debug&&job.DebugAttemptsWritten!=new FileInfo(Path.Combine(resultFolder,"attempts.idx")).Length/8)throw new Exception("debug trace count mismatch");
   var page=lab.Page("self",id,"all",1,100);if(page.Rows.Count!=100||page.Rows[0].Account!="fixture0@example.test")throw new Exception("page regression");
  }
   // v30 no longer creates data/history.sqlite (it carried the tasks/proxy_entries/
   // device_entries tables). Task databases are read-only input for TaskDatabaseInspector.
   if(File.Exists(Path.Combine(data,"history.sqlite")))throw new Exception("legacy history database must not be recreated");
   var summaries=TaskDatabaseInspector.List(data);var found=summaries.SingleOrDefault(item=>item.Id==id)??throw new Exception("task database not enumerable");
   Console.WriteLine($"SQLITE debug={debug} history.sqlite=False databases={summaries.Count} rows={found.DatabaseRows} committed={found.Committed} state={found.State} sourceAvailable={found.SourceAvailable}");
   if(bounded&&(summaries.Count!=1||found.DatabaseRows!=1000||found.Committed!=1000||found.State!="Completed"||!found.SourceAvailable))throw new Exception("task database summary regression");
  var after=SHA256.HashData(await File.ReadAllBytesAsync(source));if(!hash.SequenceEqual(after))throw new Exception("source changed");
 }

 var legacy=Path.Combine(root,"legacy");Directory.CreateDirectory(legacy);var legacyData=Path.Combine(legacy,"evidence.jsonl");
 var legacyLine=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Evidence(0));
 using(var f=File.Create(legacyData)){while(f.Length<8*1024*1024+8192){f.Write(legacyLine);f.WriteByte(10);}}
 File.WriteAllBytes(Path.Combine(legacy,"evidence.idx"),[]);var oldLength=new FileInfo(legacyData).Length;
 using(var store=Store(legacy,true,false))append.Invoke(store,[Evidence(1)]);
 var newLength=new FileInfo(legacyData).Length;Console.WriteLine($"LEGACY existing={oldLength} after={newLength}");if(bounded&&oldLength!=newLength)throw new Exception("oversized legacy history rewritten or grown");
 var integrated=Path.Combine(root,"integrated");Directory.CreateDirectory(integrated);var integratedSource=Path.Combine(integrated,"synthetic.txt");
 await File.WriteAllLinesAsync(integratedSource,Enumerable.Range(0,10000).Select(i=>$"fixture{i}----MockOnly{i}"));var sourceBytes=await File.ReadAllBytesAsync(integratedSource);var integratedData=Path.Combine(integrated,"data");string integratedId;
 using(var lab=new DataFileWorkspace(integratedData,accountVerifier:new EvidenceVerifier())){
  var ready=lab.StartLocal("self",integratedSource,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=4,DelayMs=1,ValidateRowFormat=false});integratedId=job.Id;var deadline=DateTime.UtcNow.AddSeconds(30);
  while(job.State=="Running"){if(DateTime.UtcNow>deadline)throw new Exception("integrated deadline");await Task.Delay(10);job=lab.Get("self",job.Id);}
  if(job.State!="Completed"||job.RowsCommitted!=10000||job.Counts.GetValueOrDefault("Other")!=10000)throw new Exception("cap changed outcomes");
  var tail=lab.Page("self",job.Id,"all",100,100).Rows[^1];var bytes=new FileInfo(Path.Combine(integratedData,job.ResultDirectory,"evidence.jsonl")).Length;
  using var exported=new MemoryStream();await lab.ExportAsync("self",job.Id,"all",exported,default);if(!exported.ToArray().SequenceEqual(sourceBytes))throw new Exception("export changed by cap");
  Console.WriteLine($"INTEGRATED state={job.State} rows={job.RowsCommitted} evidence={bytes} lastLimited={tail.BusinessCode=="NORMAL_DETAIL_LIMIT"} exportExact=True");
  if(bounded&&(bytes>8*1024*1024||tail.BusinessCode!="FIXTURE_10000"+new string('码',90)))throw new Exception("SQL outcome must survive optional cache limit");
 }
 // v30 keeps no in-process history: a cold workspace must refuse the task, and the
 // only durable view is the per-task results.sqlite surfaced by TaskDatabaseInspector.
 using(var reopened=new DataFileWorkspace(integratedData)){
  var refused=false;try{reopened.Get("self",integratedId);}catch(InvalidOperationException){refused=true;}
  if(!refused)throw new Exception("v30 must not resume a task from disk");
  if(File.Exists(Path.Combine(integratedData,"history.sqlite")))throw new Exception("legacy history database must not be recreated");
  var database=TaskDatabaseInspector.List(integratedData).SingleOrDefault(item=>item.Id==integratedId)??throw new Exception("task database not enumerable");
  Console.WriteLine($"REOPEN state=unavailable databaseRows={database.DatabaseRows} committed={database.Committed} sourceAvailable={database.SourceAvailable}");
  if(bounded&&(database.DatabaseRows!=10000||database.Committed!=10000||!database.SourceAvailable))throw new Exception("task database readback failed");
 }
 Console.WriteLine("PASS: synthetic storage, source unchanged, page readback, debug detail, normal no attempts; no external requests");
} finally {Directory.Delete(root,true);}

sealed class EvidenceVerifier:IAccountVerifier {
 public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)=>Task.FromResult(new AccountVerificationResult(AccountOutcome.Other,Evidence:new(503,"FIXTURE_"+request.Record.LineNumber+new string('码',90),new string('复',64),"case:"+new string('测',300),"detail:"+new string('错',300),true)));
}
