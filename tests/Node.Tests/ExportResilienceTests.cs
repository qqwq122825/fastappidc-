using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Node.Contracts;
using Node.Engine;
using Node.Host;

internal static class ExportResilienceTests
{
 public static IEnumerable<(string Name,Func<Task> Run)> Cases()
 {
  yield return("Late malformed business row does not abort a full result bundle",LateMalformed);
  yield return("Single-category anomalous bundle is a ZIP with explicit rejection report",SingleMalformed);
  yield return("All-malformed bundle completes with zero fabricated credentials",AllMalformed);
  yield return("Filtered Other export isolates incomplete saved fields and controls",FilteredIncomplete);
  yield return("Strict TXT still rejects malformed rows; details export retains every row",StrictAndDetails);
  yield return("Recovery exports malformed committed rows without original TXT",Recovery);
  yield return("Valid single-category bundle preserves plain TXT and password whitespace",ValidSingle);
  yield return("Generated recovery batch is ASCII CRLF without BOM",BatchBytes);
  yield return("Recovery wrapper validates input, literal task files and waits for GUI EXE",BatchContract);
 }
 static void Check(bool ok,string why){if(!ok)throw new Exception(why);}
 static long Rejected(FileExportView v)=>(long?)v.GetType().GetProperty("RejectedRows")?.GetValue(v)??-1;
 static async Task<FileExportView> Export(Fixture f,string format)
 {
  var v=f.Lab.StartExport("self",f.Job.Id,"all",format);var end=DateTime.UtcNow.AddSeconds(15);
  while(v.State=="Running"){Check(DateTime.UtcNow<end,"export deadline");await Task.Delay(5);v=f.Lab.GetExport("self",v.Id);}return v;
 }
 static string Hash(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
 static async Task<Dictionary<string,string>> Contents(string path)
 {
  using var z=ZipFile.OpenRead(path);Check(!z.Entries.Any(e=>e.FullName=="导出说明.txt"),"导出包不应包含导出说明.txt");var d=new Dictionary<string,string>();foreach(var e in z.Entries){using var r=new StreamReader(e.Open());d.Add(e.FullName,await r.ReadToEndAsync());}return d;
 }
 static async Task LateMalformed()
 {
  using var f=await Fixture.Create(1000,[940]);var source=Hash(f.Source);var db=Hash(f.Db);var v=await Export(f,"accountPasswordBundle");
  Console.WriteLine($"OBS late-row state={v.State} processed={v.RowsWritten} rejected={Rejected(v)} error-row940={v.Error.Contains("第940行")}");
  Check(v.State=="Completed","bundle aborted on malformed row");var files=await Contents(f.Lab.ExportDownloadPath("self",v.Id));var credentials=files.Where(x=>x.Key.EndsWith("_账号密码.txt")).ToArray();var text=string.Concat(credentials.Select(x=>x.Value));
  Check(v.RowsWritten==1000&&Rejected(v)==1,"processed/rejected accounting");Check(text.Split("\r\n",StringSplitOptions.RemoveEmptyEntries).Length==999&&!text.Contains("----\r\n"),"valid credential rows lost/fabricated");
  Check(files["异常行清单.txt"].Contains("940\tOther\t")&&!files.ContainsKey("导出说明.txt"),"anomaly absent from archive");
  Check(credentials.Any(x=>x.Key.Contains("(999)"))&&credentials.Any(x=>x.Key.Contains("(0)")),"entry names must use actual credential counts");Check(source==Hash(f.Source)&&db==Hash(f.Db),"export changed source or stored results");Console.WriteLine("OBS late-row credential-lines=999 anomalies=1 original-source-and-db-unchanged=True");
 }
 static async Task SingleMalformed()
 {
  using var f=await Fixture.Create(4,[3],single:true);var v=await Export(f,"accountPasswordBundle");Console.WriteLine($"OBS single-anomaly state={v.State} zip={v.Name.EndsWith(".zip")} rejected={Rejected(v)}");Check(v.State=="Completed"&&v.Name.EndsWith(".zip")&&Rejected(v)==1,"single category needs archive to retain anomaly report");var d=await Contents(f.Lab.ExportDownloadPath("self",v.Id));Check(d.ContainsKey("异常行清单.txt")&&d.Values.Any(x=>x.Contains("fixture4@example.test----MockOnly4 trailing ")),"tail valid row lost");
 }
 static async Task AllMalformed()
 {
  using var f=await Fixture.Create(2,[1,2],single:true);var v=await Export(f,"accountPasswordBundle");Console.WriteLine($"OBS all-anomalous state={v.State} processed={v.RowsWritten} rejected={Rejected(v)}");Check(v.State=="Completed"&&Rejected(v)==2&&v.RowsWritten==2,"all malformed must publish only explicit anomalies, not abort");var d=await Contents(f.Lab.ExportDownloadPath("self",v.Id));Check(d.Where(x=>x.Key.EndsWith("_账号密码.txt")).All(x=>x.Value==""),"invalid credentials fabricated");Check(d["异常行清单.txt"].Contains("1\tPasswordCorrect\t")&&d["异常行清单.txt"].Contains("2\tPasswordCorrect\t"),"anomaly rows dropped");
 }
 static async Task FilteredIncomplete()
 {
  using var f=await Fixture.Create(4,[3]);
  using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=f.Db,Pooling=false}.ToString())){db.Open();using var c=db.CreateCommand();c.CommandText="UPDATE results SET account=$account,password=NULL WHERE line=3";c.Parameters.AddWithValue("$account","partial\naccount@example.test");c.ExecuteNonQuery();}
  var before=Hash(f.Db);var v=f.Lab.StartExport("self",f.Job.Id,"Other","accountPasswordBundle");var end=DateTime.UtcNow.AddSeconds(10);while(v.State=="Running"){Check(DateTime.UtcNow<end,"filtered export deadline");await Task.Delay(5);v=f.Lab.GetExport("self",v.Id);}
  Console.WriteLine($"OBS filtered-incomplete state={v.State} rejected={Rejected(v)}");Check(v.State=="Completed"&&Rejected(v)==1,"selected Other export still aborted");var files=await Contents(f.Lab.ExportDownloadPath("self",v.Id));Check(files["异常行清单.txt"].Contains("partial\\naccount@example.test")&&Hash(f.Db)==before,"incomplete available fields not extracted safely, or DB changed");
 }
 static async Task StrictAndDetails()
 {
  using var f=await Fixture.Create(4,[3]);var strict=await Export(f,"accountPassword");var details=await Export(f,"details");var text=await File.ReadAllTextAsync(f.Lab.ExportDownloadPath("self",details.Id));Console.WriteLine($"OBS strict={strict.State} details={details.State} details-rows={details.RowsWritten}");Check(strict.State=="Failed"&&strict.Error.Contains("第3行")&&details.State=="Completed"&&details.RowsWritten==4&&text.Contains("3\t\t\tOther\t"),"strict/details behavior changed or diagnostics lost");
 }
 static async Task Recovery()
 {
  using var f=await Fixture.Create(4,[3]);File.Delete(f.Source);var before=Hash(f.Db);var result=await CrashRecoveryExporter.ExportTaskAsync(f.Data,f.Folder);var files=await Contents(result.ZipPath);var text=string.Concat(files.Where(x=>x.Key.StartsWith("分类账号密码/")).Select(x=>x.Value));Console.WriteLine($"OBS recovery rows={result.Rows} credentials={text.Split("\r\n",StringSplitOptions.RemoveEmptyEntries).Length} source-needed=False");Check(result.Rows==4&&text.Split("\r\n",StringSplitOptions.RemoveEmptyEntries).Length==3&&files.Any(x=>x.Key.StartsWith("全部数据_")&&x.Value.Contains("3\t\t\tOther\t"))&&Hash(f.Db)==before,"recovery dropped rows or mutated DB");
 }
 static async Task ValidSingle()
 {
  using var f=await Fixture.Create(4,[],single:true);var v=await Export(f,"accountPasswordBundle");var text=await File.ReadAllTextAsync(f.Lab.ExportDownloadPath("self",v.Id));Console.WriteLine($"OBS valid-single state={v.State} txt={v.Name.EndsWith(".txt")} lines={text.Split("\r\n",StringSplitOptions.RemoveEmptyEntries).Length}");Check(v.State=="Completed"&&v.Name.EndsWith(".txt")&&text==string.Concat(Enumerable.Range(1,4).Select(n=>$"fixture{n}@example.test----MockOnly{n} trailing \r\n")),"valid single bundle compatibility");
 }
 static Task BatchBytes()
 {
  var temp=Path.Combine(Path.GetTempPath(),"node-batch-bytes-"+Guid.NewGuid().ToString("N"));var previous=Environment.GetEnvironmentVariable("NODE_DATA_DIR");try{Environment.SetEnvironmentVariable("NODE_DATA_DIR",temp);var path=RecoveryBatch.Ensure();var bytes=File.ReadAllBytes(path);var ascii=bytes.All(x=>x<128);var crlf=bytes.Count(x=>x==10)==bytes.Count(x=>x==13);Console.WriteLine($"OBS generated-batch ascii={ascii} crlf={crlf} starts-echo-off={Encoding.ASCII.GetString(bytes).StartsWith("@echo off\r\n")}");Check(ascii&&crlf&&Encoding.ASCII.GetString(bytes).StartsWith("@echo off\r\n"),"recovery batch must not carry UTF8 BOM, non-ASCII prompt bytes or bare LF");}finally{Environment.SetEnvironmentVariable("NODE_DATA_DIR",previous);Directory.Delete(temp,true);}return Task.CompletedTask;
 }
 static Task BatchContract()
 {
  using var resource=typeof(RecoveryBatch).Assembly.GetManifestResourceStream("Node.Host.RecoveryExport.bat")!;using var reader=new StreamReader(resource);var s=reader.ReadToEnd();var okay=s.Contains("TryParse")&&s.Contains("-LiteralPath")&&s.Contains("-File")&&s.Contains("Start-Process")&&s.Contains("-Wait")&&!s.Contains("EnableDelayedExpansion")&&s.Split('\n').All(x=>x.Length<8191);Console.WriteLine($"OBS recovery-wrapper validated-literal-wait={okay}; Windows cmd execution=NOT_RUN_MACOS");Check(okay,"recovery wrapper needs numeric validation, actual files, literal paths and explicit GUI wait");return Task.CompletedTask;
 }

 // v30 helpers: the task lives in memory only, so tests publish injected
 // categories into the live job view instead of reopening a second database.
 static DataFileWorkspace v30Lab(string data)=>new(data);
 static void v30Publish(DataFileWorkspace workspace,string id,DataFileView view)
 {
  var jobs=(System.Collections.IDictionary)typeof(DataFileWorkspace).GetField("jobs",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.GetValue(workspace)!;
  var job=jobs["self:"+id]??throw new InvalidOperationException("fixture task missing");
  job.GetType().GetField("View")!.SetValue(job,view);
 }
 sealed class Fixture:IDisposable
 {
  public string Root="",Data="",Source="",Folder="";public string Db=>Path.Combine(Folder,"results.sqlite");public DataFileWorkspace Lab=null!;public DataFileView Job=null!;
  public static async Task<Fixture> Create(int count,int[] invalid,bool single=false)
  {
   var f=new Fixture{Root=Path.Combine(Path.GetTempPath(),"node-export-resilience-"+Guid.NewGuid().ToString("N"))};Directory.CreateDirectory(f.Root);f.Data=Path.Combine(f.Root,"data");f.Source=Path.Combine(f.Root,"input.txt");File.WriteAllText(f.Source,string.Join('\n',Enumerable.Range(1,count).Select(n=>$"fixture{n}@example.test----MockOnly{n} trailing ")));
   var lab=new DataFileWorkspace(f.Data);{var ready=lab.StartLocal("self",f.Source,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=4,DelayMs=1,ValidateRowFormat=false,SuccessPercent=100});var end=DateTime.UtcNow.AddSeconds(15);while(job.State=="Running"){Check(DateTime.UtcNow<end,"fixture task deadline");await Task.Delay(5);job=lab.Get("self",job.Id);}Check(job.State=="Completed",job.Error);f.Job=job;f.Folder=Path.Combine(f.Data,job.ResultDirectory);}
   using(var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=f.Db,Pooling=false}.ToString())){db.Open();foreach(var n in invalid){using var cmd=db.CreateCommand();cmd.CommandText="UPDATE results SET account=NULL,password=NULL,result=$result WHERE line=$line";cmd.Parameters.AddWithValue("$result",single?"PasswordCorrect":"Other");cmd.Parameters.AddWithValue("$line",n);Check(cmd.ExecuteNonQuery()==1,"fixture bad line exists");}}
   var manifest=Path.Combine(f.Folder,"job.json");var json=JsonNode.Parse(File.ReadAllText(manifest))!;var counts=json["view"]!["counts"]!.AsObject();foreach(var key in counts.Select(x=>x.Key).ToArray())counts[key]=0;counts["PasswordCorrect"]=single?count:count-invalid.Length;if(!single)counts["Other"]=invalid.Length;File.WriteAllText(manifest,json.ToJsonString());
   // This fixture tests malformed credentials, NOT conflicting checkpoints.
   // Keep both durable summaries consistent with the injected SQL categories;
   // RecoveryPolicy.Tests separately proves one-sided corruption is rejected.
   var view=json["view"]!.Deserialize<DataFileView>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
   // v30: there is no history catalogue to keep in step, so the injected
   // categories are published into the live task view directly.
   v30Publish(lab,f.Job.Id,view);f.Lab=lab;f.Job=lab.Get("self",f.Job.Id);return f;
  }
  public void Dispose(){Lab.Dispose();Directory.Delete(Root,true);}
 }
}
