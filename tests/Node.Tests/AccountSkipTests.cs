using System.Collections.Concurrent;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;

internal static class AccountSkipTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Account identity hashes exact account only, preserves case/space, supports BOM and3/4 dashes",()=>
        {
            Check(AccountSuccessIndex.Key("\uFEFFfixture----one"u8,true)==AccountSuccessIndex.Key("fixture---two"u8,false),"same account, different password");Check(AccountSuccessIndex.Key("Fixture----one"u8,false)!=AccountSuccessIndex.Key("fixture----one"u8,false),"case is not guessed");Check(AccountSuccessIndex.Key("fixture ----one"u8,false)!=AccountSuccessIndex.Key("fixture----one"u8,false),"spaces not silently normalized");Check(AccountSuccessIndex.Key("bad line"u8,false) is null&&AccountSuccessIndex.Key(new byte[]{255,45,45,45,112},false) is null,"invalid account is not deduplicated");return Task.CompletedTask;
        });
        yield return ("Streaming account key reader reuses SHA state but exactly matches reference hashes",()=>
        {
            var inputs=Enumerable.Range(0,50000).Select(i=>System.Text.Encoding.UTF8.GetBytes($"fixture{i}----MockOnly{i}")).ToArray();var clock=System.Diagnostics.Stopwatch.StartNew();var expected=inputs.Select(b=>AccountSuccessIndex.Key(b,false)).ToArray();var oneShot=clock.Elapsed.TotalMilliseconds;clock.Restart();using var reader=new AccountKeyReader();for(var i=0;i<inputs.Length;i++)Check(reader.Read(inputs[i],false)==expected[i],"same SHA256 identity, no weakened collision policy");var reused=clock.Elapsed.TotalMilliseconds;Check(reader.Read("fixture49999----different"u8,false)==expected[^1],"password ignored by small account cache");Console.WriteLine($"ACCOUNT_KEY_BENCH rows=50000 oneShotMs={oneShot:F1} reuseMs={reused:F1}");return Task.CompletedTask;
        });
        yield return ("Success lookup has bounded cache/pending, batches writes and survives eviction/reopen",async()=>
        {
            var dir=Folder();var path=Path.Combine(dir,"account-success.sqlite");await using(var index=new AccountSuccessIndex(path,16))
            {
                for(var i=1;i<=6000;i++){var key=AccountSuccessIndex.Key(System.Text.Encoding.UTF8.GetBytes($"fixture{i}----MockOnly"),false)!.Value;await index.MarkSucceededAsync(key,i,default);Check(index.FindSuccess(key)==i&&index.CachedAccounts<=16&&index.PendingAccounts<=4096,"published immediately without unbounded cache");}
                await index.CompleteAsync();Check(index.SucceededAccounts==6000,"unique success count");
            }
            await using var reopened=new AccountSuccessIndex(path,16);for(var i=1;i<=6000;i+=47){var key=AccountSuccessIndex.Key(System.Text.Encoding.UTF8.GetBytes($"fixture{i}----other"),false)!.Value;Check(reopened.FindSuccess(key)==i,"Bloom positives confirmed from disk after LRU eviction/restart");}Check(reopened.CachedAccounts<=16&&reopened.SucceededAccounts==6000,"bounded after reopen");
        });
        yield return ("Out-of-order successes retain earliest input line for safe committed-prefix recovery",async()=>
        {
            var dir=Folder();var path=Path.Combine(dir,"success.sqlite");var key=AccountSuccessIndex.Key("fixture----MockOnly"u8,false)!.Value;await using(var index=new AccountSuccessIndex(path)){await index.MarkSucceededAsync(key,200,default);await index.MarkSucceededAsync(key,2,default);Check(index.FindSuccess(key)==2&&index.SucceededAccounts==1,"later response from earlier row updates minimum, not success count");}
            await using var reopened=new AccountSuccessIndex(path,committedRows:10);Check(reopened.FindSuccess(key)==2&&reopened.SucceededAccounts==1,"prefix prune must not discard account already successful in committed row2");
        });
        yield return ("100 rows10 workers skip known-success accounts without device uses; history/export persist",async()=>
        {
            var dir=Folder();var source=Path.Combine(dir,"100.txt");await File.WriteAllLinesAsync(source,Enumerable.Range(0,100).Select(i=>$"fixture{i%10:D2}----MockOnly{i/10:D2}"));var verifier=new TrackedVerifier();var data=Path.Combine(dir,"data");using var lab=new DataFileWorkspace(data,new Registrar(),verifier);var ready=lab.StartLocal("self",source,true);var done=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){SkipAfterAccountSuccess=true,UseDevicePool=true,DeviceMaxUses=100,DeviceCooldownSeconds=0,Concurrency=10,DelayMs=20,SuccessPercent=35,Seed=20261201}).Id);
            var rows=lab.Page("self",done.Id,"all",1,100).Rows;var skipped=rows.Count(x=>x.Status=="Skipped");Check(done.State=="Completed"&&rows.Count==100&&skipped>0&&done.AccountsSkipped==skipped&&verifier.Calls==100-skipped&&done.DeviceUsesStarted==verifier.Calls,"success-only skip counter and device use");Check(verifier.Peak<=10&&verifier.Peak>1,"different/same accounts may verify concurrently");Check(rows.Where(x=>x.Status=="Skipped").All(x=>x.HttpStatus is null&&x.DeviceUsed==0&&x.DeviceId==""&&x.BusinessCode=="ACCOUNT_ALREADY_SUCCEEDED"),"no fabricated HTTP/device use for skipped rows");Check(done.AccountsSucceeded==rows.Where(x=>x.Status=="PasswordCorrect").Select(x=>x.Account).Distinct().Count(),"only confirmed-success accounts recorded");
            Check(lab.Page("self",done.Id,"Skipped",1,100).Total==skipped,"category filter reads the committed prefix");using var output=new MemoryStream();await lab.ExportAsync("self",done.Id,"Skipped",output,default);Check(output.Length>0,"skipped source records export without rescanning all input");using var reopened=new DataFileWorkspace(data);Check(reopened.Current("self") is null,"restart shows no task");Check(TaskDatabaseInspector.List(data).Single(x=>x.Id==done.Id).DatabaseRows==100,"database keeps every row for command-line export");Console.WriteLine($"ACCOUNT_SKIP_100 concurrency=10 peak={verifier.Peak} verified={verifier.Calls} skipped={skipped} correct={done.Counts["PasswordCorrect"]} rows=100");
        });
        yield return ("2000 already-inflight same-account requests finish; new4100-row work skips after first success",async()=>
        {
            var dir=Folder();var source=Path.Combine(dir,"4100.txt");await File.WriteAllLinesAsync(source,Enumerable.Range(1,4100).Select(i=>$"same-fixture----MockOnly{i}"));var verifier=new InflightVerifier();using var lab=new DataFileWorkspace(Path.Combine(dir,"data"),accountVerifier:verifier);var ready=lab.StartLocal("self",source,true);var job=lab.StartSimulation("self",ready.Id,new(){SkipAfterAccountSuccess=true,Concurrency=2000,DeviceCooldownSeconds=0,DelayMs=1});
            try{await verifier.AllEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));Check(verifier.Calls==2000,"same account was NOT serialized");verifier.Winner.TrySetResult();await Until(()=>lab.Get("self",job.Id).AccountsSucceeded==1);Check(verifier.Calls==2000,"success stops new requests, not existing ones");}finally{verifier.Winner.TrySetResult();verifier.Others.TrySetResult();}
            var done=await Wait(lab,job.Id);Check(done.State=="Completed"&&verifier.Calls==2000&&done.Counts["PasswordCorrect"]==1&&done.Counts["PasswordIncorrect"]==1999&&done.Counts["Skipped"]==2100&&done.AccountsSkipped==2100,"inflight preserved, remaining2100 success-skipped");Console.WriteLine("ACCOUNT_SKIP_2000 concurrency=2000 peak=2000 verified=2000 correct=1 incorrect=1999 skipped=2100 rows=4100");
        });
        yield return ("Only password-correct enables skipping; new task has independent success scope",async()=>
        {
            var dir=Folder();var source=Path.Combine(dir,"duplicates.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly1\nfixture----MockOnly2\nfixture----MockOnly3\nfixture----MockOnly4\n");var verifier=new TrackedVerifier{Forced=AccountOutcome.PasswordCorrect};using var lab=new DataFileWorkspace(Path.Combine(dir,"data"),new Registrar(),verifier);var ready=lab.StartLocal("self",source,true);
            for(var task=0;task<2;task++){var done=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){SkipAfterAccountSuccess=true,UseDevicePool=true,Concurrency=1,DelayMs=1}).Id);Check(done.Counts["Skipped"]==3&&done.AccountsSkipped==3&&done.DeviceUsesStarted==1,"known success skips do not wait for3s device cooldown");}
            Check(verifier.Calls==2,"new task rechecks its own input, no cross-task success leakage");
            foreach(var outcome in new[]{AccountOutcome.PasswordIncorrect,AccountOutcome.TwoFactor,AccountOutcome.Locked,AccountOutcome.NotActivated,AccountOutcome.NotExists,AccountOutcome.Timeout,AccountOutcome.Other}){verifier.Forced=outcome;var done=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){SkipAfterAccountSuccess=true,Concurrency=10,DelayMs=1}).Id);Check(done.Counts["Skipped"]==0&&done.AccountsSucceeded==0&&done.RowsCommitted==4,"non-success is not a skip trigger");}
        });
    }
    private static string Folder(){var p=Path.Combine(Path.GetTempPath(),"account-skip-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(p);return p;}
    private static void Check(bool condition,string message){if(!condition)throw new InvalidOperationException(message);}
    private static async Task Until(Func<bool> ready){var end=DateTime.UtcNow.AddSeconds(20);while(!ready()){Check(DateTime.UtcNow<end,"fixture deadline");await Task.Delay(10);}}
    private static async Task<DataFileView> Wait(DataFileWorkspace lab,string id){DataFileView view=null!;await Until(()=>{view=lab.Get("self",id);return view.State!="Running";});return view;}
    private sealed class Registrar:IDeviceRegistrar
    {
        public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)=>Task.FromResult(new RegisteredDevice("fixture-"+Guid.NewGuid().ToString("N"),DateTimeOffset.UtcNow));
        public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
    }
    private sealed class TrackedVerifier:IAccountVerifier
    {
        public int Calls,Peak;private int active;public AccountOutcome? Forced;
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken token){Interlocked.Increment(ref Calls);var now=Interlocked.Increment(ref active);int old;do{old=Peak;if(old>=now)break;}while(Interlocked.CompareExchange(ref Peak,now,old)!=old);try{await Task.Delay(r.DelayMs,token);var outcome=Forced??Enum.Parse<AccountOutcome>(DataFileWorkspace.MockOutcome(r.Record.LineNumber,r.Seed,r.SuccessPercent));return new(outcome,Evidence:MockResponseMapper.For(outcome));}finally{Interlocked.Decrement(ref active);}}
    }
    private sealed class InflightVerifier:IAccountVerifier
    {
        public int Calls;public readonly TaskCompletionSource AllEntered=new(TaskCreationOptions.RunContinuationsAsynchronously),Winner=new(TaskCreationOptions.RunContinuationsAsynchronously),Others=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken token){if(Interlocked.Increment(ref Calls)==2000)AllEntered.TrySetResult();await(r.Record.LineNumber==1?Winner:Others).Task.WaitAsync(token);return new(r.Record.LineNumber==1?AccountOutcome.PasswordCorrect:AccountOutcome.PasswordIncorrect);}
    }
}
