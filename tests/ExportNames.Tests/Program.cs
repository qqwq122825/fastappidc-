using OfflineFixtures;
using Node.Engine;
using Node.Contracts;
using System.IO.Compression;
using System.Text.RegularExpressions;
var dir=Path.Combine(Path.GetTempPath(),"export-count-probe-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
try {
 var source=Path.Combine(dir,"synthetic.txt");
 await File.WriteAllLinesAsync(source,Enumerable.Range(0,205).Select(i=>$"fixture{i}@example.test----MockOnly{i}"));
 var original=await File.ReadAllBytesAsync(source);
 using var lab=OfflineWorkspace.Create(Path.Combine(dir,"data"));
 async Task<DataFileView> Job(int success) {
  var ready=lab.StartLocal("self",source,true);
  var item=lab.StartSimulation("self",ready.Id,new(){Concurrency=4,DelayMs=1,ValidateRowFormat=false,SuccessPercent=success,Seed=20261201});
  var end=DateTime.UtcNow.AddSeconds(20);
  while(item.State=="Running"){if(DateTime.UtcNow>end)throw new Exception("job timeout");await Task.Delay(10);item=lab.Get("self",item.Id);}
  if(item.State!="Completed")throw new Exception(item.State);return item;
 }
 string Clean(string name)=>Regex.Replace(name,@"^\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}","TIME");
 void Name(string label,string name,long rows){Console.WriteLine($"{label}: {Clean(name)}; rows={rows}");if(!name.Contains($"({rows})"))throw new Exception("missing count: "+name);}
 async Task Export(DataFileView job,string category,string format) {
  var item=lab.StartExport("self",job.Id,category,format);var end=DateTime.UtcNow.AddSeconds(20);
  while(item.State=="Running"){if(DateTime.UtcNow>end)throw new Exception("export timeout");await Task.Delay(10);item=lab.GetExport("self",item.Id);}
  if(item.State!="Completed")throw new Exception(item.State+": "+item.Error);
  Name(format+"/"+category,item.Name,item.RowsWritten);
  var path=lab.ExportDownloadPath("self",item.Id);
  if(item.Name.EndsWith(".zip")){using var zip=ZipFile.OpenRead(path);long total=0;foreach(var entry in zip.Entries){using var reader=new StreamReader(entry.Open());var content=await reader.ReadToEndAsync();var count=content.Split("\r\n",StringSplitOptions.RemoveEmptyEntries).LongLength;Name("  entry",entry.Name,count);total+=count;}if(total!=item.RowsWritten)throw new Exception("ZIP rows");}
  else {var lines=await File.ReadAllLinesAsync(path);if(lines.LongLength!=item.RowsWritten||lines.Any(x=>!Regex.IsMatch(x,@"^fixture\d+@example\.test----MockOnly\d+$")))throw new Exception("TXT content changed");}
 }
 var job=await Job(20);
 await Export(job,"all","accountPassword");await Export(job,"PasswordCorrect","accountPassword");await Export(job,"Timeout","accountPassword");await Export(job,"all","accountPasswordBundle");
 var single=await Job(100);await Export(single,"all","accountPasswordBundle");
 var empty=lab.StartLocal("self",source,true);await Export(empty,"all","accountPasswordBundle");
 var after=await File.ReadAllBytesAsync(source);if(!original.SequenceEqual(after))throw new Exception("source modified");
 Console.WriteLine("PASS: TXT content, ZIP row totals, 205 rows, filtered, zero, single category, original unchanged");
} finally {Directory.Delete(dir,true);}
