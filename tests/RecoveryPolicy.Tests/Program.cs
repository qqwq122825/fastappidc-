using OfflineFixtures;
using System.IO.Compression;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
var root=Path.GetFullPath(args.Length>0?args[0]:Path.Combine(Path.GetTempPath(),"recovery-policy-"+Guid.NewGuid().ToString("N")));Directory.CreateDirectory(root);
var observations=new List<JsonElement>();
void Emit(object r){observations.Add(JsonSerializer.SerializeToElement(r));Console.WriteLine(JsonSerializer.Serialize(r));}
void Check(bool ok,string why){if(!ok)throw new Exception(why);}
async Task Until(Func<bool> check){var sw=Stopwatch.StartNew();while(!check()){if(sw.ElapsedMilliseconds>14000)throw new TimeoutException("fixture did not settle");await Task.Delay(12);}}
void Sql(string file,string stmt,string? id=null){using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=file,Pooling=false}.ToString());c.Open();using var cmd=c.CreateCommand();cmd.CommandText=stmt;if(id!=null)cmd.Parameters.AddWithValue("$id",id);cmd.ExecuteNonQuery();}
string Scalar(string file,string stmt){using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=file,Pooling=false,Mode=SqliteOpenMode.ReadOnly}.ToString());c.Open();using var cmd=c.CreateCommand();cmd.CommandText=stmt;return cmd.ExecuteScalar()?.ToString()??"";}
async Task<(string data,string folder,string id,string input)> Seed(string name){
 var dir=Path.Combine(root,name);Directory.CreateDirectory(dir);var f=Path.Combine(dir,"inert.txt");File.WriteAllLines(f,Enumerable.Range(1,4).Select(i=>"record-"+i+"----inert"));var data=Path.Combine(dir,"data");using var ws=OfflineWorkspace.Create(data,accountVerifier:new Local());
 var src=ws.StartLocal("self",f,true);var j=ws.StartSimulation("self",src.Id,new(){StartRow=2,Concurrency=1,DelayMs=1,UseProxyFlow=false,UseDevicePool=false,ValidateRowFormat=false});await Until(()=>!ws.IsBusy&&ws.Get("self",j.Id).State!="Running");var final=ws.Get("self",j.Id);if(final.State!="Completed"||final.RowsCommitted!=3)throw new Exception("bad fixture");return(data,Path.Combine(data,j.ResultDirectory),j.Id,src.Id);}
void Clone(string file,long from,long to){
 using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=file,Pooling=false}.ToString());c.Open();
 using var columns=c.CreateCommand();columns.CommandText="PRAGMA table_info(results)";var names=new List<string>();using(var r=columns.ExecuteReader())while(r.Read())names.Add(r.GetString(1));
 using var cmd=c.CreateCommand();cmd.CommandText="INSERT INTO results SELECT "+string.Join(',',names.Select(n=>n=="line"?"$to":"\""+n+"\""))+" FROM results WHERE line=$from";cmd.Parameters.AddWithValue("$to",to);cmd.Parameters.AddWithValue("$from",from);cmd.ExecuteNonQuery();
}
foreach(var k in new[]{"valid","short_count","hole_same_count","different_causes","different_counts","different_states","missing_metadata","extra_tail","extra_both_sides","empty_prefix","last_long_max","overflow_interval","negative_counts","matching_wrong_counts","unknown_category","matching_failed","recovery_annotation","history_json","metadata_json","missing_results","different_start","mixed_prefix_bundle"}){
 var(data,folder,id,sourceId)=await Seed(k);var hist=Path.Combine(data,"history.sqlite");var manifest=Path.Combine(folder,"job.json");var result=Path.Combine(folder,"results.sqlite");var orig=JsonNode.Parse(File.ReadAllText(manifest))!;var v=orig["view"]!;
 if(k is "valid" or "short_count" or "hole_same_count"){v["state"]="Running";v["rowsCommitted"]=0;v["rowsFinished"]=0;foreach(var x in v["counts"]!.AsObject().Select(z=>z.Key).ToArray())v["counts"]![x]=0;File.WriteAllText(manifest,orig.ToJsonString());}
 if(k=="short_count")Sql(result,"DELETE FROM results WHERE line=3");
 if(k=="hole_same_count")Sql(result,"UPDATE results SET line=5 WHERE line=3");
 if(k=="different_causes"||k=="different_states"){v["state"]="Failed";v["error"]="fixture: metadata write failed";File.WriteAllText(manifest,orig.ToJsonString());}
 if(k=="different_causes")Sql(hist,"UPDATE tasks SET state='Failed',view_json=json_set(view_json,'$.State','Failed','$.Error','fixture: history write failed') WHERE id=$id",id);
 if(k=="different_counts"){v["counts"]!["Other"]=0;v["counts"]!["Skipped"]=3;File.WriteAllText(manifest,orig.ToJsonString());}
 string? healthyId=null;
 if(k=="different_states"){using var tmp=OfflineWorkspace.Create(data,accountVerifier:new Local());var fj=tmp.StartSimulation("self",sourceId,new(){Concurrency=1,DelayMs=1,ValidateRowFormat=false});await Until(()=>!tmp.IsBusy&&tmp.Get("self",fj.Id).State!="Running");healthyId=fj.Id;}
 if(k is "extra_tail" or "extra_both_sides"){Clone(result,4,5);if(k=="extra_both_sides")Clone(result,2,1);}
 if(k is "empty_prefix" or "last_long_max" or "overflow_interval" or "negative_counts" or "matching_wrong_counts" or "matching_failed" or "recovery_annotation"){
  if(k=="empty_prefix"){v["rowsCommitted"]=0;foreach(var x in v["counts"]!.AsObject().Select(z=>z.Key).ToArray())v["counts"]![x]=0;}
  if(k=="last_long_max"){Sql(result,"DELETE FROM results WHERE line<>4;UPDATE results SET line=9223372036854775807");v["startRow"]=long.MaxValue;v["rowsCommitted"]=1;v["counts"]!["Other"]=1;}
  if(k=="overflow_interval")v["startRow"]=long.MaxValue;
  if(k=="negative_counts"){v["counts"]!["Other"]=4;v["counts"]!["Skipped"]=-1;}
  if(k=="matching_wrong_counts"){v["counts"]!["Other"]=0;v["counts"]!["Skipped"]=3;}
  if(k is "matching_failed" or "recovery_annotation"){v["state"]="Failed";v["error"]="fixture stable cause";}
  File.WriteAllText(manifest,orig.ToJsonString());
  using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=hist,Pooling=false}.ToString());c.Open();using var update=c.CreateCommand();update.CommandText="UPDATE tasks SET state=$state,view_json=$view WHERE id=$id";update.Parameters.AddWithValue("$id",id);update.Parameters.AddWithValue("$state",v["state"]!.ToString());update.Parameters.AddWithValue("$view",JsonSerializer.Serialize(v.Deserialize<DataFileView>(new JsonSerializerOptions(JsonSerializerDefaults.Web))));update.ExecuteNonQuery();
  if(k=="recovery_annotation"){v["error"]="fixture stable cause；已恢复历史终态，元数据修复失败：IOException";File.WriteAllText(manifest,orig.ToJsonString());}
 }
 if(k=="mixed_prefix_bundle"){
  Clone(result,2,1);Clone(result,4,5);Sql(result,"UPDATE results SET result='PasswordCorrect' WHERE line=2");v["counts"]!["Other"]=2;v["counts"]!["PasswordCorrect"]=1;File.WriteAllText(manifest,orig.ToJsonString());
  Sql(hist,"UPDATE tasks SET view_json=json_set(view_json,'$.Counts.Other',2,'$.Counts.PasswordCorrect',1) WHERE id=$id",id);
 }
 if(k=="unknown_category")Sql(result,"UPDATE results SET result='Unknown' WHERE line=3");
 if(k=="history_json")Sql(hist,"UPDATE tasks SET view_json='invalid JSON' WHERE id=$id",id);
 if(k=="metadata_json")File.WriteAllText(manifest,"invalid JSON");
 if(k=="missing_results")File.Move(result,result+".fixture");
 if(k=="different_start"){v["startRow"]=1;File.WriteAllText(manifest,orig.ToJsonString());}
 if(k=="missing_metadata")File.Move(manifest,manifest+".fixture");
 var before=File.Exists(manifest)?File.ReadAllText(manifest):null;
 using var cold=OfflineWorkspace.Create(data);string? listError=null,detailError=null,listBefore=null,listCause=null,listAfter=null,detailState=null,detailCause=null,otherGet=null;long? rows=null,previewTotal=null,reportedSkipped=null,actualSkipped=null;long[]? pageRows=null,previewRows=null;bool resultsListOk=false,paginationOk=false,historyUnchanged=false,exportOk=true;var historyBefore=Scalar(hist,"select view_json from tasks where id='"+id+"'");
 try{var row=cold.History("self").Items.Single(h=>h.Id==id);listBefore=row.State;listCause=row.View.Error;}catch(Exception e){listError=e.GetType().Name+": "+e.Message;}
 try{var view=cold.Get("self",id);detailState=view.State;detailCause=view.Error;rows=view.RowsCommitted;reportedSkipped=view.Counts.GetValueOrDefault("Skipped");actualSkipped=cold.Page("self",id,"Skipped",1,20).Rows.Count;var page=cold.Page("self",id,"all",1,20);pageRows=page.Rows.Select(x=>x.LineNumber).ToArray();var preview=cold.Preview("self",id,"all","");previewRows=preview.Rows.Select(x=>x.LineNumber).ToArray();previewTotal=preview.Total;
 if(k is "valid" or "extra_tail" or "extra_both_sides" or "empty_prefix" or "last_long_max" or "mixed_prefix_bundle"){
  foreach(var format in new[]{"details","accountPassword","accountPasswordBundle"}){
   var exporting=cold.StartExport("self",id,"all",format);await Until(()=>cold.GetExport("self",exporting.Id).State!="Running");var final=cold.GetExport("self",exporting.Id);Check(final.State=="Completed","export completed "+k+" "+format);var file=cold.ExportDownloadPath("self",exporting.Id);var lines=new List<string>();
   if(final.Name.EndsWith(".zip")){using var zip=ZipFile.OpenRead(file);foreach(var entry in zip.Entries){using var reader=new StreamReader(entry.Open());lines.AddRange(reader.ReadToEnd().Split(new[]{"\r\n","\n"},StringSplitOptions.RemoveEmptyEntries));}}
   else lines.AddRange(File.ReadAllLines(file));
   if(format=="details")lines.RemoveAt(0);
   exportOk&=lines.Count==view.RowsCommitted;
   if(format=="details")exportOk&=lines.Select(line=>long.Parse(line.Split('\t')[0])).SequenceEqual(pageRows!);
  }
 }
 }catch(Exception e){detailError=e.GetType().Name+": "+e.Message;}
 try{listAfter=cold.History("self").Items.Single(x=>x.Id==id).View.Error;}catch(Exception){ }
 try{otherGet=cold.Get("self",healthyId??sourceId).State;}catch(Exception e){otherGet=e.GetType().Name;}
 try{var results=cold.History("self",resultsOnly:true);resultsListOk=results.Items.Any(x=>x.Id==id);var paged=Enumerable.Range(0,(int)cold.History("self").Total).SelectMany(offset=>cold.History("self",offset,1).Items).ToArray();paginationOk=paged.Any(x=>x.Id==id)&&(healthyId==null||paged.Any(x=>x.Id==healthyId&&x.State=="Completed"));}catch(Exception){}
 historyUnchanged=historyBefore==Scalar(hist,"select view_json from tasks where id='"+id+"'");
 var after=File.Exists(manifest)?File.ReadAllText(manifest):null;
 Emit(new{k,diskLines=Scalar(k=="missing_results"?result+".fixture":result,"select group_concat(line) from (select line from results order by line)"),listError,listBefore,listCause,detailState,detailCause,detailError,rows,pageRows,previewRows,previewTotal,reportedSkipped,actualSkipped,listAfter,otherGet,manifestModified=before!=after,resultsListOk,paginationOk,historyUnchanged,exportOk,manifestState=after==null||k=="metadata_json"?null:JsonNode.Parse(after)!["view"]!["state"]!.ToString()});}
foreach(var name in new[]{"before_watchdog","after_watchdog"}){
 var dir=Path.Combine(root,"admin-"+name);Directory.CreateDirectory(dir);var f=Path.Combine(dir,"inert.txt");File.WriteAllText(f,"fixture-only----dummy\n");var v=new Administrative();using var ws=OfflineWorkspace.Create(Path.Combine(dir,"data"),accountVerifier:v);
 var src=ws.StartLocal("self",f,true);var j=ws.StartSimulation("self",src.Id,new(){DelayMs=1,Concurrency=1,RowDeadlineSeconds=1,ProxyTimeoutSeconds=2,UseDevicePool=false,UseProxyFlow=false,ValidateRowFormat=false});await v.Entered.Task.WaitAsync(TimeSpan.FromSeconds(6));if(name=="after_watchdog")await Until(()=>ws.Get("self",j.Id).RowsRecovered==1);ws.Cancel("self",j.Id);await Until(()=>!ws.IsBusy&&ws.Get("self",j.Id).State!="Running");var end=ws.Get("self",j.Id);var page=ws.Page("self",j.Id,"all",1,20);Emit(new{k="stop_"+name,end.State,end.Error,end.RowsRecovered,end.RowsCommitted,end.AccountsSkipped,rows=page.Rows.Select(x=>new{x.LineNumber,x.Status,x.BusinessCode}).ToArray()});}
foreach(var x in observations){
 var k=x.GetProperty("k").GetString()!;
 if(k.StartsWith("stop_")){
  var after=k=="stop_after_watchdog";Check(x.GetProperty("RowsCommitted").GetInt64()==1&&x.GetProperty("rows").GetArrayLength()==1,"one persisted stop row");
  Check(x.GetProperty("Error").GetString()!.Contains(after?"用户停止未验证0行；未回传占位1行":"用户停止未验证1行；未回传占位0行"),"exclusive stop counts "+k);continue;
 }
 Check(x.GetProperty("listError").ValueKind==JsonValueKind.Null&&x.GetProperty("resultsListOk").GetBoolean()&&x.GetProperty("paginationOk").GetBoolean(),"history isolated and pageable "+k);
 if(k is "valid" or "extra_tail" or "extra_both_sides" or "empty_prefix" or "last_long_max" or "matching_failed" or "recovery_annotation" or "mixed_prefix_bundle"){
  Check(x.GetProperty("detailError").ValueKind==JsonValueKind.Null,"valid detail "+k);
  var expected=k=="empty_prefix"?Array.Empty<long>():k=="last_long_max"?new[]{long.MaxValue}:new long[]{2,3,4};
  Check(x.GetProperty("pageRows").EnumerateArray().Select(z=>z.GetInt64()).SequenceEqual(expected)&&x.GetProperty("previewRows").EnumerateArray().Select(z=>z.GetInt64()).SequenceEqual(expected),"bounded prefix "+k);Check(x.GetProperty("exportOk").GetBoolean(),"bounded exports "+k);
  if(k is "matching_failed" or "recovery_annotation")Check(x.GetProperty("detailState").GetString()=="Failed"&&x.GetProperty("listCause").GetString()==x.GetProperty("listAfter").GetString(),"stable failed cause "+k);
 }else{
  Check(x.GetProperty("listBefore").GetString()=="Failed"&&x.GetProperty("listCause").GetString()!.StartsWith("历史记录不可用／冲突：")&&x.GetProperty("detailError").ValueKind==JsonValueKind.String,"explicit conflict "+k);
  Check(!x.GetProperty("manifestModified").GetBoolean()&&x.GetProperty("historyUnchanged").GetBoolean(),"preserve both evidence records "+k);
  if(k=="different_states")Check(x.GetProperty("otherGet").GetString()=="Completed","healthy task survives conflict");
 }
}
Console.WriteLine(JsonSerializer.Serialize(new{allPassed=true,cases=observations.Count,externalRequests=0}));
sealed class Local:IAccountVerifier{public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken t)=>Task.FromResult(new AccountVerificationResult(AccountOutcome.Other,Evidence:new(null,"LOCAL_DONE","mock","inert data"))); }
sealed class Administrative:IAccountVerifier{public TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken t){Entered.TrySetResult();try{await Task.Delay(Timeout.Infinite,r.PreparationStop);}catch(OperationCanceledException)when(r.PreparationStop.IsCancellationRequested){throw new AccountPreparationStoppedException();}throw new InvalidOperationException("unreachable");}}
