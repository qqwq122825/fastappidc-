using OfflineFixtures;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
using System.Collections;
using System.Reflection;
internal static class CategoryCacheTests
{
 public static IEnumerable<(string Name,Func<Task> Run)> Cases()
 {
  yield return("Dashboard counts abbreviate ten-thousands without changing underlying integers",()=>
  {
   foreach(var (input,expected) in new (long,string)[]{(0,"0"),(9999,"9,999"),(10000,"1万"),(10001,"1万"),(10500,"1.05万"),(427680,"42.77万"),(427354,"42.74万"),(360450,"36.05万"),(66750,"6.68万"),(100000000,"1亿"),(123456789,"1.23亿"),(long.MaxValue,"92233720368.55亿")})Check(DashboardNumbers.Count(input)==expected,$"number unit {input}");
   return Task.CompletedTask;
  });
  yield return("Each category independently caches100 returned rows before an ordered commit gap",async()=>
  {
   var dir=Path.Combine(Path.GetTempPath(),"category-cache-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var verifier=new GatedVerifier();
   try
   {
    var source=Path.Combine(dir,"input.txt");await File.WriteAllLinesAsync(source,Enumerable.Range(1,1210).Select(i=>$"person{i}@example.test----SyntheticOnly{i}"));using var lab=OfflineWorkspace.Create(Path.Combine(dir,"data"),accountVerifier:verifier);
    var ready=lab.StartLocal("self",source,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=16,ValidateRowFormat=false,ProxyRetryCount=0});var end=DateTime.UtcNow.AddSeconds(10);
    while((job=lab.Get("self",job.Id)).RowsFinished<1209){Check(DateTime.UtcNow<end,"all non-gated rows returned");await Task.Delay(10);}
    Check(job.State=="Running"&&job.RowsCommitted==0&&job.Counts["Other"]==9,"held first row blocks SQL prefix but not live counts");
    foreach(var category in new[]{"PasswordCorrect","PasswordIncorrect","NotActivated","NotExists","TwoFactor","Timeout","Locked","Other"})
    {
     var preview=lab.Preview("self",job.Id,category);var expected=(int)Math.Min(100,job.Counts[category]);
     Check(preview.Preview&&preview.LiveCache&&preview.Rows.Count==expected,$"{category} independent cache expected{expected} got{preview.Rows.Count}");
     Check(preview.Rows.All(row=>row.Status==category),"no cross-category contamination");
    }
    Check(lab.Preview("self",job.Id,"all").Rows.Count==100,"all cache separately capped100");
    Check(lab.Preview("self",job.Id,"Other","person2@example.test").Rows.Single().LineNumber==2,"pending category exact query");
    Check(lab.Preview("self",job.Id,"all","person2@example.test").Rows.Single().LineNumber==2,"all query searches independent category caches, not only busy all-queue");
    lab.Pause("self",job.Id,true);Check(lab.Preview("self",job.Id,"Other").Rows.Count==9,"pause keeps rare category cache");lab.Pause("self",job.Id,false);
    var jobs=(IDictionary)typeof(DataFileWorkspace).GetField("jobs",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(lab)!;var state=jobs["self:"+job.Id]!;var cache=(IDictionary)state.GetType().GetField("LiveByCategory")!.GetValue(state)!;
    Check(cache.Count<=DataFileWorkspace.Categories.Length,"bounded number of category queues");
    foreach(var queue in cache.Values)Check((int)queue!.GetType().GetProperty("Count")!.GetValue(queue)!<=100,"every category queue stays <=100");
    verifier.Release.TrySetResult();while((job=lab.Get("self",job.Id)).State=="Running"){Check(DateTime.UtcNow<end,"completion after gate release");await Task.Delay(10);}
    Check(job.State=="Completed"&&job.RowsCommitted==1210,"all results persisted after commit catches up");
    Check(cache.Count==0,"terminal transition releases every category cache");var old=lab.Preview("self",job.Id,"Other");Check(!old.LiveCache&&old.Rows.Count==9,"terminal view uses durable SQL");
    var export=lab.StartExport("self",job.Id,"all","accountPassword");while(export.State=="Running"){Check(DateTime.UtcNow<end,"export bounded");await Task.Delay(10);export=lab.GetExport("self",export.Id);}Check(export.State=="Completed"&&export.RowsWritten==1210,"cache limits never cap full export");
    Console.WriteLine("CATEGORY_CACHE gate=1 returned=1209 committedBeforeRelease=0 rareOther=9 eachClassMax=100 finalRows=1210 exportRows=1210");
   }
   finally{verifier.Release.TrySetResult();Directory.Delete(dir,true);}
  });
 }
 static void Check(bool condition,string text){if(!condition)throw new Exception(text);}
 sealed class GatedVerifier:IAccountVerifier
 {
  public TaskCompletionSource Release{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
  public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
  {
   var n=request.Record.LineNumber;if(n==1)await Release.Task.WaitAsync(token);
   var outcome=n is>=2 and<=10?AccountOutcome.Other:n is>=11 and<=160?AccountOutcome.PasswordCorrect:n is>=161 and<=310?AccountOutcome.PasswordIncorrect:n is>=311 and<=460?AccountOutcome.NotActivated:n is>=461 and<=610?AccountOutcome.NotExists:n is>=611 and<=760?AccountOutcome.TwoFactor:n is>=761 and<=910?AccountOutcome.Timeout:AccountOutcome.Locked;
   return new(outcome,Evidence:new VerificationEvidence(200,"FIXTURE",IsSimulated:true){Stage=1,IsTimeout=outcome==AccountOutcome.Timeout});
  }
 }
}
