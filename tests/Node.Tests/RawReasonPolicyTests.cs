using Microsoft.Data.Sqlite;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Apple;
using Node.Engine.Verification;

internal static class RawReasonPolicyTests
{
    const string Raw="Synthetic Apple original response marker for raw retention policy";
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Non-debug Timeout omits raw reason from SQLite, preview and details export",()=>Stored(false,false,false));
        yield return ("Debug Timeout retains sanitized original reason",()=>Stored(true,false,false));
        yield return ("Non-debug Other retains sanitized original reason",()=>Stored(false,true,false));
        yield return ("Non-debug Timeout with legacy deferred setting still caps attempts and omits raw reason",()=>Stored(false,false,true));
        yield return ("Non-debug live Timeout hides both raw column and raw error payload",()=>Live(false));
        yield return ("Debug live Timeout retains original reason",()=>Live(true));
    }
    static void Check(bool ok,string reason){if(!ok)throw new InvalidOperationException(reason);}
    static async Task Stored(bool debug,bool other,bool deferred)
    {
        using var f=new Fixture(debug,other,false);var done=await f.Done(f.Start(deferred));var row=f.Lab.Page("self",done.Id,"all",1,100).Rows.Single();var retain=debug||other;
        var expectedStatus=other?"Other":"Timeout";var expectedCount=other?0:1;
        Console.WriteLine($"OBS stored debug={debug} other={other} deferred={deferred} status={row.Status} timeouts={row.TimeoutCount} raw-present={row.AppleRawReason.Length>0}");
        Check(row.Status==expectedStatus&&row.TimeoutCount==expectedCount&&row.HttpStatus==200,"category/counter/basic response fields changed");
        Check((row.AppleRawReason==Raw)==retain&&(!retain?row.AppleRawReason.Length==0:true),"raw reason retention disagrees with debug/category policy");
        var folder=Path.Combine(f.Data,done.ResultDirectory);
        using(var db=new SqliteConnection("Data Source="+Path.Combine(folder,"results.sqlite")+";Pooling=False")){db.Open();using var c=db.CreateCommand();c.CommandText="SELECT apple_raw_reason IS NULL FROM results WHERE line=1";Check(((long)c.ExecuteScalar()! ==1)==!retain,"SQLite must omit (NULL), not merely hide, the suppressed raw reason");}
        var export=f.Lab.StartExport("self",done.Id,"all","details");var until=DateTime.UtcNow.AddSeconds(5);
        while(export.State=="Running"){Check(DateTime.UtcNow<until,"export deadline");await Task.Delay(5);export=f.Lab.GetExport("self",export.Id);}Check(export.State=="Completed",export.Error);
        var text=await File.ReadAllTextAsync(f.Lab.ExportDownloadPath("self",export.Id));Check(text.Contains(Raw)==retain,"details export bypassed retention policy");
        if(!retain)Check(!File.ReadAllText(Path.Combine(folder,"evidence.jsonl")).Contains(Raw),"normal evidence sidecar persisted raw text");
        if(deferred)Check(done.DeferredTimeoutsQueued==0&&done.DeferredRetriesCompleted==0,"legacy deferred setting appended forbidden fresh-device attempts");
    }
    static async Task Live(bool debug)
    {
        using var f=new Fixture(debug,false,true);var id=f.Start(false);await f.Verify.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));DataFileRow? row=null;
        var until=DateTime.UtcNow.AddSeconds(5);
        try
        {
            while(row is null){Check(DateTime.UtcNow<until,"live preview deadline");row=f.Lab.Page("self",id,"all",1,100).Rows.SingleOrDefault(r=>r.LineNumber==1);if(row is null)await Task.Delay(5);}
            Check(f.Lab.Get("self",id).State=="Running","fixture did not exercise the live cache");
            Console.WriteLine($"OBS live debug={debug} status={row.Status} timeouts={row.TimeoutCount} raw-column={row.AppleRawReason.Length>0} raw-payload={row.SoftwareError?.RawError.Length>0}");
            Check(row.Status=="Timeout"&&row.TimeoutCount==1,"live timeout result/counter changed");
            Check((row.AppleRawReason==Raw)==debug&&((row.SoftwareError?.RawError??"")==Raw)==debug,"live raw text bypassed debug switch");
        }
        finally{f.Verify.Release.TrySetResult();await f.Done(id);}
    }
    sealed class Fixture:IDisposable
    {
        readonly string root=Path.Combine(Path.GetTempPath(),"raw-reason-policy-"+Guid.NewGuid().ToString("N"));readonly DataFileView ready;readonly bool debug;
        public string Data{get;}public DataFileWorkspace Lab{get;}public Verifier Verify{get;}
        public Fixture(bool debug,bool other,bool live)
        {
            this.debug=debug;Directory.CreateDirectory(root);Data=Path.Combine(root,"data");var input=Path.Combine(root,"rows.txt");File.WriteAllText(input,live?"first----MockOnly\nsecond----MockOnly":"first----MockOnly");Verify=new(other,live);Lab=new(Data,accountVerifier:Verify);ready=Lab.StartLocal("self",input,true);
        }
        public string Start(bool deferred)=>Lab.StartSimulation("self",ready.Id,new(){DebugMode=debug,Concurrency=2,DelayMs=1,ValidateRowFormat=false,ProxyRetryCount=1,DeferredTimeoutLimit=deferred?5:0}).Id;
        public async Task<DataFileView> Done(string id)
        {var until=DateTime.UtcNow.AddSeconds(10);while(true){var done=Lab.Get("self",id);if(done.State!="Running"){Check(done.State=="Completed",done.Error);return done;}Check(DateTime.UtcNow<until,"task deadline");await Task.Delay(5);}}
        public void Dispose(){Verify.Release.TrySetResult();Lab.Dispose();try{Directory.Delete(root,true);}catch(IOException){}}
    }
    sealed class Verifier(bool other,bool live):IAccountVerifier
    {
        public readonly TaskCompletionSource SecondStarted=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            if(live&&request.Record.LineNumber==2){SecondStarted.TrySetResult();await Release.Task.WaitAsync(token);return new(AccountOutcome.PasswordCorrect,Evidence:new(200,"FIXTURE_OK",IsSimulated:true));}
            var ec=other?-22421:-22405;var verdict=AppleVerdict.Classify(ec,Raw);
            return new(verdict.Outcome,Evidence:new VerificationEvidence(200,verdict.Code,Reason:verdict.Detail){Stage=0,Ec=ec,SoftwareError=new(){Category="Protocol",ErrorType=verdict.Code,Reason=verdict.Detail,RawError=Raw}},Retryable:AppleVerdict.IsRetryCode(verdict.Code));
        }
    }
}
