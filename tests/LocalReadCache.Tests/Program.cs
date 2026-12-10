using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
using Node.Probes;
using Node.Real.Facade;
using OfflineTaskUiHost;

var root=Path.Combine(Path.GetTempPath(),"local-read-cache-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
var flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
object Get(object o,string n)=>o.GetType().GetField(n,flags)!.GetValue(o)!;
void Set(object o,string n,object? value)=>o.GetType().GetField(n,flags)!.SetValue(o,value);
void Check(bool value,string name){if(!value)throw new Exception(name);}
var report=new SortedDictionary<string,object?>();var owner=Guid.Parse("33333333-3333-3333-3333-333333333333");var key=owner.ToString("N");
try {
 using var ws=new DataFileWorkspace(Path.Combine(root,"data"),DispatchProxy.Create<IDeviceRegistrar,Never>(),DispatchProxy.Create<IAccountVerifier,Never>());
 var input=Path.Combine(root,"input.txt");File.WriteAllText(input,"synthetic----inert\n");var ready=ws.StartLocal(key,input,true);
 var job=((IDictionary)Get(ws,"jobs"))[key+":"+ready.Id]!;var folder=(string)Get(job,"Folder");var sync=Get(ws,"sync");
 var storeType=typeof(DataFileWorkspace).Assembly.GetType("Node.Engine.SqliteResultStore")!;
 using(var empty=(IDisposable)Activator.CreateInstance(storeType,folder,ready.Id,false)!) {}
 void Sql(string sql){using var db=new SqliteConnection("Data Source="+Path.Combine(folder,"results.sqlite")+";Pooling=False");db.Open();using var cmd=db.CreateCommand();cmd.CommandText=sql;cmd.ExecuteNonQuery();}
 Sql("""
 WITH RECURSIVE seq(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM seq WHERE n<200)
 INSERT INTO results(line,account,password,result,code,simulated,elapsed_ms,srp_us,timeout_count,source_offset,source_length,device_used,device_limit,reason_code,proxy_id,device_id)
 SELECT n,'person'||n||'@example.test','inert',CASE WHEN n<=150 THEN 'Other' ELSE 'Parsed' END,'LOCAL',1,0,0,0,0,1,0,0,0,0,0 FROM seq;
 """);
 void Publish(long prefix,long version,long other,long parsed,string state="Running") {
  var counts=DataFileWorkspace.Categories.ToDictionary(x=>x,_=>0L);counts["Other"]=other;counts["Parsed"]=parsed;
  lock(sync){Set(job,"DurableCounts",counts);Set(job,"View",ready with{State=state,Mode="LocalFixture",StartRow=1,SqliteResultsVersion=1,RowsCommitted=prefix,RowsFinished=5000,RowsRead=5000,PreviewContentVersion=version,Counts=state=="Running"?new(){["Other"]=4000,["Parsed"]=1000}:new(counts)});}
 }
 DataFilePage Recent(string category)=>ws.PageCommitted(key,ready.Id,category,1,100,"",true);
 long Reads()=>(long)Get(job,"PreviewReadCount");int Entries()=>((IDictionary)Get(job,"CommittedPreview")).Count;
 Publish(120,0,120,0);var first=Recent("Other");
 Check(first.Total==120&&first.Rows.Count==100&&first.Rows[0].LineNumber==21&&Reads()==1,"same-publication durable count, not 4000 live results");
 first.Rows.Clear();var isolated=Recent("Other");Check(isolated.Rows.Count==100&&Reads()==1,"caller cannot mutate cached rows");
 Publish(150,0,150,0);var appended=Recent("Other");
 Check(appended.Total==150&&appended.Rows[0].LineNumber==51&&appended.Rows[^1].LineNumber==150&&Reads()==2,"append evicts earliest30 and keeps latest100");
 report["fifo_initial_and_append_sql_reads"]=Reads();report["fifo_sql_rows_loaded"]=Get(job,"PreviewRowsLoaded");report["fifo_first_line_after_append"]=appended.Rows[0].LineNumber;report["fifo_last_line_after_append"]=appended.Rows[^1].LineNumber;Check((long)Get(job,"PreviewRowsLoaded")==130,"append fetches only30 new rows, not another100");report["durable_total_not_live"]=appended.Total;
 Sql("UPDATE results SET result='Parsed' WHERE line=120");Publish(150,1,149,1);
 var changed=Recent("Other");Check(changed.Total==149&&changed.Rows[0].LineNumber==50&&!changed.Rows.Any(row=>row.LineNumber==120)&&Reads()==3,"in-place classification invalidates rows");
 Sql("UPDATE results SET debug_reason='updated-local-reason' WHERE line=100");Publish(150,2,149,1);
 var reason=Recent("Other");Check(reason.Rows.Single(row=>row.LineNumber==100).Reason=="updated-local-reason"&&Reads()==4,"same counts but changed content invalidates rows");
 report["classification_and_reason_invalidation"]=true;
 var partial=Recent("Parsed");Check(partial.Rows.Count==1,"short category starts partial");
 Publish(200,2,149,51);var grew=Recent("Parsed");Check(grew.Total==51&&grew.Rows.Count==51,"partial cache refills on appended matching rows");
 var entriesBeforeSearch=Entries();
 for(var i=1;i<=25;i++)_ =ws.PageCommitted(key,ready.Id,"all",1,100,$"person{i}@example.test");
 Check(Entries()==2,"search strings do not grow the category cache");
 var second=ws.PageCommitted(key,ready.Id,"Other",2,100);Check(second.Rows.Count==49&&second.Rows[0].LineNumber==101,"other pages are read, not first100 cache");
 Check((long)Get(job,"CommittedCountFallbacks")==0,"known committed counts never issue COUNT by category");
 report["category_count_sql_fallbacks"]=Get(job,"CommittedCountFallbacks");report["category_cache_entries"]=Entries();report["search_queries_added_cache_entries"]=Entries()-entriesBeforeSearch;report["partial_preview_refills"]=true;
 // Get returns detached collections, and the UI route does not synchronously wait on the workspace lock.
 var publicView=ws.Get(key,ready.Id);publicView.Counts.Clear();Check(ws.Get(key,ready.Id).Counts.Count>0,"view dictionary copy remains isolated");
 var stages=new ConcurrentDictionary<string,int>();stages["local-b"]=1;stages["local-a"]=3;Set(job,"LiveStages",stages);
 Check(ws.Get(key,ready.Id).ActiveStages.Keys.First()=="local-a","stage projection remains ordered");
 var facade=(RealTaskFacade)RuntimeHelpers.GetUninitializedObject(typeof(RealTaskFacade));Set(facade,"workspace",ws);Set(facade,"dataRoot",Path.Combine(root,"data"));Set(facade,"store",new ProviderSettingsStore(root));Set(facade,"pools",new Dictionary<string,ProxyPoolService>());Set(facade,"poolSync",new object());Set(facade,"stopping",new CancellationTokenSource());
 HostRouting.CurrentId=Guid.Parse(ready.Id);var route=HostRouting.Create(facade,new ProviderSettingsStore(root),owner);
 foreach(var path in new[]{"/files/current","/activity"}) {
  using var entered=new ManualResetEventSlim();using var returned=new ManualResetEventSlim();Exception? error=null;
  var thread=new Thread(()=>{try{entered.Set();var pending=route(path,HttpMethod.Get,null,default);returned.Set();pending.GetAwaiter().GetResult();}catch(Exception e){error=e;returned.Set();}});
  lock(sync){thread.Start();Check(entered.Wait(5000)&&returned.Wait(1000),"status returns Task while workspace mutex held");}
  Check(thread.Join(5000)&&error is null,"status finishes after mutex released");
 }
 report["status_and_activity_nonblocking"]=true;
 foreach(var category in DataFileWorkspace.Categories.Prepend("all"))_ =Recent(category);
 Check(Entries()==DataFileWorkspace.Categories.Length+1&&Entries()==14,"known filter domain bounds cache to 14 entries including all");
 report["maximum_filter_cache_entries"]=Entries();
 // Completion retains the bounded display FIFO, not the processing queue.
 Publish(200,2,149,51,"Completed");_ =ws.Get(key,ready.Id);Check(Entries()==14,"completion retains selected task category previews");
 var readsAtCompletion=Reads();_ =Recent("Other");Check(Reads()==readsAtCompletion,"completed FIFO is reused without SQL");
 report["completed_category_cache_entries"]=Entries();
 // Another selected task immediately releases the previous task's display cache.
 var nextId=Guid.NewGuid().ToString("N");var nextJob=Activator.CreateInstance(job.GetType())!;
 Set(nextJob,"Owner",key);Set(nextJob,"View",new DataFileView{Id=nextId,State="Completed",Mode="LocalFixture",SqliteResultsVersion=1,StartRow=1,Counts=DataFileWorkspace.Categories.ToDictionary(x=>x,_=>0L)});
 Set(nextJob,"DurableCounts",DataFileWorkspace.Categories.ToDictionary(x=>x,_=>0L));
 ((IDictionary)Get(ws,"jobs"))[key+":"+nextId]=nextJob;
 _ =ws.PageCommitted(key,nextId,"Other",1,100,"",true);Check(Entries()==0,"task switch releases previous FIFO");
 report["task_switch_old_cache_entries"]=Entries();
 await ws.DisposeAsync();Check(((IDictionary)Get(nextJob,"CommittedPreview")).Count==0,"dispose releases current FIFO");report["disposed_cache_entries"]=0;
 // Real local store mutation, separate from the published-view fixture above.
 var mutationFolder=Path.Combine(root,"mutation");Directory.CreateDirectory(mutationFolder);
 using(var store=(IDisposable)Activator.CreateInstance(storeType,mutationFolder,Guid.NewGuid().ToString("N"),false)!) {
  storeType.GetMethod("Append")!.Invoke(store,[1L,new AccountCredentials("synthetic","inert"),"Other",0L,1L,new VerificationEvidence(IsSimulated:true),0,0,0,0,0,0,0,0]);
  storeType.GetMethod("EnqueueDeferred")!.Invoke(store,[1L,"LOCAL"]);storeType.GetMethod("Flush")!.Invoke(store,null);
  Check((long)storeType.GetProperty("ContentVersion")!.GetValue(store)! ==0,"append does not invalidate already full preview");
  storeType.GetMethod("UpdateDeferred")!.Invoke(store,[1L,new AccountCredentials("synthetic","inert"),"Parsed",new VerificationEvidence(IsSimulated:true),0,0,0,0,0,0,0,0]);storeType.GetMethod("Flush")!.Invoke(store,null);
  Check((long)storeType.GetProperty("ContentVersion")!.GetValue(store)! ==1,"in-place update advances content version");
 }
 report["in_place_store_version_advances"]=true;report["business_interface_calls"]=Never.Calls;report["external_requests"]=0;Check(Never.Calls==0,"pure local tests");
 Console.WriteLine(JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
}finally{Directory.Delete(root,true);}
public class Never:DispatchProxy {public static int Calls;protected override object? Invoke(MethodInfo? method,object?[]? args){Interlocked.Increment(ref Calls);throw new InvalidOperationException("Business operations forbidden in read-cache fixture");}}
