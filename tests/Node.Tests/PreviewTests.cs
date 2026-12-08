using Microsoft.Data.Sqlite;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
using System.Reflection;
using System.Security.Cryptography;
internal static class PreviewTests
{
 public static IEnumerable<(string Name,Func<Task> Run)> Cases()
 {
  yield return("Preview caps100, exact indexed email searches beyond first100; export remains complete",async()=>
  {
   var dir=Path.Combine(Path.GetTempPath(),"preview-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
   try
   {
    var source=Path.Combine(dir,"input.txt");await File.WriteAllLinesAsync(source,Enumerable.Range(1,1205).Select(i=>$"person{i}@example.test----MockOnly{i}"));var hash=SHA256.HashData(await File.ReadAllBytesAsync(source));var data=Path.Combine(dir,"data");string id,folder;
    using(var lab=new DataFileWorkspace(data))
    {
     var ready=lab.StartLocal("self",source,true);var view=lab.StartSimulation("self",ready.Id,new(){Concurrency=20,DelayMs=1,ValidateRowFormat=false});id=view.Id;var end=DateTime.UtcNow.AddSeconds(15);
     while(view.State=="Running"){if(DateTime.UtcNow>end)throw new Exception("preview fixture timeout");await Task.Delay(10);view=lab.Get("self",id);}
     Check(view.State=="Completed"&&view.RowsCommitted==1205,"all rows committed");folder=Path.Combine(data,view.ResultDirectory);
     var page=lab.Preview("self",id,"all");Check(page.Preview&&page.Rows.Count==100&&page.HasMore&&page.Page==1&&page.Rows[0].LineNumber==1,"first100 only");
     var queried=lab.Preview("self",id,"all","person1205@example.test");Check(queried.Rows.Single().LineNumber==1205&&!queried.HasMore,"query beyond preview");
     Check(lab.Preview("self",id,"all","missing@example.test").Rows.Count==0,"no fake matches");
     try{lab.Preview("self",id,"all","person12");throw new Exception("partial query accepted");}catch(ArgumentException){}
     using(var db=new SqliteConnection("Data Source="+Path.Combine(folder,"results.sqlite")+";Pooling=False")){db.Open();using var cmd=db.CreateCommand();cmd.CommandText="EXPLAIN QUERY PLAN SELECT * FROM results WHERE account='person1205@example.test' ORDER BY line LIMIT101".Replace("LIMIT101","LIMIT 101");using var reader=cmd.ExecuteReader();var detail="";while(reader.Read())detail+=reader.GetString(3);Check(detail.Contains("results_by_account")&&detail.Contains("SEARCH"),"indexed exact lookup");reader.Close();cmd.CommandText="DROP INDEX results_by_account";cmd.ExecuteNonQuery();}
     Check(lab.Preview("self",id,"all","person1205@example.test").Rows.Count==1,"old SQL tasks lazily gain index");
     var jobs=(System.Collections.IDictionary)typeof(DataFileWorkspace).GetField("jobs",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(lab)!;foreach(var job in jobs.Values){var cache=job!.GetType().GetField("LiveResults")!.GetValue(job)!;var count=(int)cache.GetType().GetProperty("Count")!.GetValue(cache)!;Check(count==0,"terminal task releases live display cache");}
     var after=SHA256.HashData(await File.ReadAllBytesAsync(source));Check(hash.SequenceEqual(after),"source unchanged");
    File.Delete(source);
    // v30: the running process still reads and exports without the source file;
    // a new process must not reopen the task at all.
    Check(lab.Preview("self",id,"all","person1205@example.test").Rows.Single().Password=="MockOnly1205","search without source TXT");
     var export=lab.StartExport("self",id,"all","accountPassword");var exportEnd=DateTime.UtcNow.AddSeconds(10);while(export.State=="Running"){Check(DateTime.UtcNow<exportEnd,"export bounded");await Task.Delay(10);export=lab.GetExport("self",export.Id);}Check(export.State=="Completed"&&export.RowsWritten==1205,"export not capped100");
   }
   using(var reopened=new DataFileWorkspace(data))
   {
    var blocked=false;try{reopened.Preview("self",id,"all","person1205@example.test");}catch(InvalidOperationException error){blocked=error.Message.Contains("任务不存在");}
    Check(blocked,"restart does not reopen the task");
    Check(TaskDatabaseInspector.List(data).Single(x=>x.Id==id).DatabaseRows==1205,"database keeps every row for command-line export");
   }
   }
   finally{Directory.Delete(dir,true);}
  });
 }
 static void Check(bool condition,string text){if(!condition)throw new Exception(text);}
}
