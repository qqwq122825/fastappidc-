using Node.Contracts;
using Node.Engine;
using Node.Engine.Apple;
using Node.Engine.Verification;

internal static class Ec22404RetryTests
{
    const string Raw="This request could not be completed.";
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("EC:-22404 is an explicit retryable business timeout even without Try again text",Classification);
        yield return ("EC:-22404 spends configured retries, keeps last-use device and omits non-debug raw reason",OrdinaryBudget);
        yield return ("EC:-22404 recovery retains the spent timeout count on success",Resolves);
        yield return ("EC:-22404 disabled retry configuration is respected",Disabled);
        yield return ("EC:-22404 deferred retries stop at the configured timeout count ceiling",Deferred);
    }
    static void Check(bool ok,string reason){if(!ok)throw new InvalidOperationException(reason);}
    static Task Classification()
    {
        foreach(var text in new string?[]{Raw,"Error Description not available",null})
        {
            var result=AppleVerdict.Classify(-22404,text);
            Console.WriteLine($"OBS classify code={result.Code} outcome={result.Outcome} retryable={AppleVerdict.IsRetryCode(result.Code)}");
            Check(result.Outcome==AccountOutcome.Timeout&&result.Code=="EC:-22404"&&AppleVerdict.IsRetryCode(result.Code),"EC:-22404 is not in the business timeout retry set");
        }
        var unrelated=AppleVerdict.Classify(-3000303,"Error Description not available");Check(unrelated.Outcome==AccountOutcome.Other&&!AppleVerdict.IsRetryCode(unrelated.Code),"unrelated EC must not be broadened to retry");return Task.CompletedTask;
    }
    static async Task OrdinaryBudget()
    {
        using var f=new Fixture();var done=await f.Run(retries:3,deferred:0);var row=f.Row(done);
        Console.WriteLine("OBS ordinary "+f.Stats(done,row));
        Check(f.Verify.Calls==4&&row.TimeoutCount==3&&done.BusinessTimeouts==4&&row.Status=="Timeout","ordinary retries/counter incorrect");
        Check(row.BusinessCode=="EC:-22404"&&row.Ec==-22404&&row.Stage==0&&row.HttpStatus==200&&row.AppleRawReason.Length==0,"HTTP/EC/stage fields lost or non-debug raw reason retained");
        Check(f.Reg.Registered==1&&f.Reg.Deleted==1&&f.Verify.Ids.Distinct().Count()==1&&done.DeviceUsesStarted==1,"last-use ordinary retry changed/overcharged device");
    }
    static async Task Resolves()
    {
        using var f=new Fixture();f.Verify.ResolveAt=2;var done=await f.Run(retries:3,deferred:0);var row=f.Row(done);Console.WriteLine("OBS resolves "+f.Stats(done,row));
        Check(f.Verify.Calls==2&&row.Status=="PasswordCorrect"&&row.TimeoutCount==1&&done.BusinessTimeouts==1&&done.DeferredTimeoutsQueued==0,"success discarded retry count or request did not retry");
    }
    static async Task Disabled()
    {
        using var f=new Fixture();var done=await f.Run(retries:0,deferred:0);var row=f.Row(done);Console.WriteLine("OBS disabled "+f.Stats(done,row));
        Check(f.Verify.Calls==1&&row.Status=="Timeout"&&row.TimeoutCount==0&&done.DeferredTimeoutsQueued==0,"disabled retry settings ignored or wrong final category");
    }
    static async Task Deferred()
    {
        using var f=new Fixture();var done=await f.Run(retries:3,deferred:5);var row=f.Row(done);Console.WriteLine("OBS deferred "+f.Stats(done,row));
        Check(f.Verify.Calls==4&&row.Status=="Timeout"&&row.TimeoutCount==3&&done.BusinessTimeouts==4&&done.DeferredTimeoutsQueued==0&&done.DeferredRetriesCompleted==0,"legacy deferred setting must not extend the account retry cap or replace device");
        Check(row.AppleRawReason.Length==0&&row.BusinessCode=="EC:-22404","final deferred code lost or non-debug raw reason retained");
    }
    sealed class Fixture:IDisposable
    {
        readonly string root=Path.Combine(Path.GetTempPath(),"ec22404-fixture-"+Guid.NewGuid().ToString("N"));
        public Registrar Reg{get;}=new();public Verifier Verify{get;}=new();public DataFileWorkspace Lab{get;}readonly DataFileView ready;
        public Fixture(){Directory.CreateDirectory(root);var input=Path.Combine(root,"one.txt");File.WriteAllText(input,"fixture@example.test----MockOnly");Lab=new(Path.Combine(root,"data"),Reg,Verify);ready=Lab.StartLocal("self",input,true);}
        public async Task<DataFileView> Run(int retries,int deferred)
        {
            var active=Lab.StartSimulation("self",ready.Id,new(){UseDevicePool=true,DeviceMaxUses=1,DeviceCooldownSeconds=0,Concurrency=1,DelayMs=1,ProxyRetryCount=retries,DeferredTimeoutLimit=deferred,ValidateRowFormat=false});
            var end=DateTime.UtcNow.AddSeconds(10);while(true){var done=Lab.Get("self",active.Id);if(done.State!="Running"){Check(done.State=="Completed",done.Error);return done;}Check(DateTime.UtcNow<end,"fixture deadline");await Task.Delay(5);}
        }
        public DataFileRow Row(DataFileView done)=>Lab.Page("self",done.Id,"all",1,100).Rows.Single();
        public string Stats(DataFileView done,DataFileRow row)=>$"status={row.Status} code={row.BusinessCode} calls={Verify.Calls} timeoutCount={row.TimeoutCount} businessTimeouts={done.BusinessTimeouts} registered={Reg.Registered} deleted={Reg.Deleted} identities={Verify.Ids.Distinct().Count()} uses={done.DeviceUsesStarted} deferred={done.DeferredTimeoutsQueued}";
        public void Dispose(){Lab.Dispose();try{Directory.Delete(root,true);}catch(IOException){}}
    }
    sealed class Registrar:IDeviceRegistrar
    {
        public int Registered,Deleted;
        public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken t)=>Task.FromResult(new RegisteredDevice("fixture-device-"+Interlocked.Increment(ref Registered),DateTimeOffset.UtcNow));
        public Task RetireAsync(RegisteredDevice d,CancellationToken t)=>Task.CompletedTask;
        public Task DeleteAsync(RegisteredDevice d,CancellationToken t){Interlocked.Increment(ref Deleted);return Task.CompletedTask;}
    }
    sealed class Verifier:IAccountVerifier
    {
        public int Calls,ResolveAt=int.MaxValue;public List<string> Ids{get;}=[];
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken t)
        {
            Ids.Add(r.Device!.Id);if(++Calls>=ResolveAt)return Task.FromResult(new AccountVerificationResult(AccountOutcome.PasswordCorrect,Evidence:new(200,"FIXTURE_OK",IsSimulated:true)));
            var verdict=AppleVerdict.Classify(-22404,Raw);
            var evidence=new VerificationEvidence(200,verdict.Code,Reason:verdict.Detail){Ec=-22404,Stage=0,SoftwareError=new(){Category="Protocol",ErrorType=verdict.Code,Reason=verdict.Detail,RawError=Raw}};
            return Task.FromResult(new AccountVerificationResult(verdict.Outcome,Evidence:evidence,Retryable:AppleVerdict.IsRetryCode(verdict.Code)));
        }
    }
}
