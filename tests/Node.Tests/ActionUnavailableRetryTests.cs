using Node.Contracts;
using Node.Engine;
using Node.Engine.Apple;
using Node.Engine.Verification;

internal static class ActionUnavailableRetryTests
{
    const string Message="This action cannot be completed at this time";
    const string MessageCode="APPLE_ACTION_UNAVAILABLE";
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Action cannot be completed at this time matches normalized text without Try again",Classification);
        yield return ("Action-unavailable message retries even without a numeric EC",MissingEc);
        yield return ("Action-unavailable message spends ordinary retries with one last-use device",Ordinary);
        yield return ("Action-unavailable message stops at configured deferred timeout ceiling",Deferred);
        yield return ("Successful action-unavailable retry retains spent timeout count",Recovery);
        yield return ("Action-unavailable message respects disabled retry settings",Disabled);
        yield return ("Action-unavailable retry preserves debug raw text and response fields",DebugFields);
        yield return ("Wrong screenshot EC:-3000303 remains Other and never spends retries",ScreenshotCodeUnchanged);
    }
    static void Check(bool ok,string reason){if(!ok)throw new InvalidOperationException(reason);}
    static Task Classification()
    {
        foreach(var text in new[]{Message,Message+".","  THIS ACTION\tCANNOT BE COMPLETED\nAT THIS TIME  ","&#x20;"+Message})
        foreach(var ec in new long?[]{null,-9999})
        {
            var v=AppleVerdict.Classify(ec,text);Console.WriteLine($"OBS message ec={ec?.ToString()??"missing"} outcome={v.Outcome} code={v.Code} retry={AppleVerdict.IsRetryCode(v.Code)}");
            Check(v.Outcome==AccountOutcome.Timeout&&v.Code==MessageCode&&AppleVerdict.IsRetryCode(v.Code),"new literal message is not retryable without Try again");
        }
        Check(AppleVerdict.Classify(-22421,"Error Description not available").Outcome==AccountOutcome.Other,"unrelated error-description placeholder broadened to retry");
        Check(AppleVerdict.Classify(-20101,"Enter the correct password for this Apple Account").Outcome==AccountOutcome.PasswordIncorrect,"explicit password verdict changed");return Task.CompletedTask;
    }
    static async Task MissingEc()
    {
        using var f=new Fixture(missingEc:true);var done=await f.Run(1,0);var row=f.Row(done);Console.WriteLine("OBS missing-ec "+f.Stats(done,row));
        Check(row.Status=="Timeout"&&row.BusinessCode==MessageCode&&row.Ec is null&&f.Verify.Calls==2&&row.TimeoutCount==1,"missing EC prevented explicit-message retries or fabricated EC");
    }
    static async Task Ordinary()
    {
        using var f=new Fixture();var done=await f.Run(3,0);var row=f.Row(done);Console.WriteLine("OBS ordinary "+f.Stats(done,row));
        Check(row.Status=="Timeout"&&f.Verify.Calls==4&&row.TimeoutCount==3&&done.BusinessTimeouts==4,"ordinary retry/counter incorrect");
        Check(row.BusinessCode==MessageCode&&row.Ec==f.Ec&&row.HttpStatus==200&&row.Stage==0&&row.AppleRawReason.Length==0,"response fields or non-debug raw policy incorrect");
        Check(f.Reg.Registered==1&&f.Reg.Deleted==1&&f.Verify.Ids.Distinct().Count()==1&&done.DeviceUsesStarted==1,"ordinary retry changed/overcharged last-use device");
    }
    static async Task Deferred()
    {
        using var f=new Fixture();var done=await f.Run(3,5);var row=f.Row(done);Console.WriteLine("OBS deferred "+f.Stats(done,row));
        Check(row.Status=="Timeout"&&row.BusinessCode==MessageCode&&f.Verify.Calls==4&&row.TimeoutCount==3&&done.BusinessTimeouts==4,"ordinary retry cap must not be extended by a fresh-device queue");
        Check(done.DeferredTimeoutsQueued==0&&done.DeferredRetriesCompleted==0&&row.AppleRawReason.Length==0,"deferred status/raw retention incorrect");
    }
    static async Task Recovery()
    {
        using var f=new Fixture();f.Verify.ResolveAt=2;var done=await f.Run(3,0);var row=f.Row(done);Console.WriteLine("OBS recovery "+f.Stats(done,row));
        Check(row.Status=="PasswordCorrect"&&f.Verify.Calls==2&&row.TimeoutCount==1&&done.BusinessTimeouts==1,"successful retry lost counter");
    }
    static async Task Disabled()
    {
        using var f=new Fixture();var done=await f.Run(0,0);var row=f.Row(done);Console.WriteLine("OBS disabled "+f.Stats(done,row));
        Check(row.Status=="Timeout"&&f.Verify.Calls==1&&row.TimeoutCount==0&&done.DeferredTimeoutsQueued==0,"disabled retry configuration ignored");
    }
    static async Task DebugFields()
    {
        using var f=new Fixture();var done=await f.Run(1,0,true);var row=f.Row(done);Console.WriteLine("OBS debug "+f.Stats(done,row));
        Check(row.Status=="Timeout"&&f.Verify.Calls==2&&row.TimeoutCount==1&&row.AppleRawReason==Message&&row.BusinessCode==MessageCode&&row.Ec==f.Ec&&row.HttpStatus==200&&row.Stage==0,"debug raw text/response fields lost");
    }
    static async Task ScreenshotCodeUnchanged()
    {
        using var f=new Fixture(screenshotPlaceholder:true);var done=await f.Run(3,5);var row=f.Row(done);Console.WriteLine("OBS excluded-screenshot "+f.Stats(done,row));
        Check(row.Status=="Other"&&row.BusinessCode=="EC:-3000303"&&row.Ec==-3000303&&!AppleVerdict.IsRetryCode(row.BusinessCode)&&f.Verify.Calls==1&&row.TimeoutCount==0&&done.BusinessTimeouts==0&&done.DeferredTimeoutsQueued==0,"excluded screenshot code was incorrectly added to retry");
        Check(row.AppleRawReason=="Error Description not available","Other raw-reason retention changed");
    }
    sealed class Fixture:IDisposable
    {
        readonly string root=Path.Combine(Path.GetTempPath(),"action-unavailable-fixture-"+Guid.NewGuid().ToString("N"));readonly DataFileView ready;
        public Registrar Reg{get;}=new();public Verifier Verify{get;}public DataFileWorkspace Lab{get;}public long? Ec{get;}
        public Fixture(bool missingEc=false,bool screenshotPlaceholder=false)
        {
            Ec=missingEc?null:screenshotPlaceholder?-3000303:-9999;
            Directory.CreateDirectory(root);var input=Path.Combine(root,"one.txt");File.WriteAllText(input,"fixture@example.test----MockOnly");Verify=new(Ec,screenshotPlaceholder?"Error Description not available":Message);Lab=new(Path.Combine(root,"data"),Reg,Verify);ready=Lab.StartLocal("self",input,true);
        }
        public async Task<DataFileView> Run(int retries,int deferred,bool debug=false)
        {
            var id=Lab.StartSimulation("self",ready.Id,new(){DebugMode=debug,UseDevicePool=true,DeviceMaxUses=1,DeviceCooldownSeconds=0,Concurrency=1,DelayMs=1,ProxyRetryCount=retries,DeferredTimeoutLimit=deferred,ValidateRowFormat=false}).Id;
            var until=DateTime.UtcNow.AddSeconds(10);while(true){var done=Lab.Get("self",id);if(done.State!="Running"){Check(done.State=="Completed",done.Error);return done;}Check(DateTime.UtcNow<until,"task deadline");await Task.Delay(5);}
        }
        public DataFileRow Row(DataFileView done)=>Lab.Page("self",done.Id,"all",1,100).Rows.Single();
        public string Stats(DataFileView done,DataFileRow row)=>$"code={row.BusinessCode} status={row.Status} calls={Verify.Calls} timeouts={row.TimeoutCount} businessTimeouts={done.BusinessTimeouts} registered={Reg.Registered} deleted={Reg.Deleted} identities={Verify.Ids.Distinct().Count()} uses={done.DeviceUsesStarted} raw-present={row.AppleRawReason.Length>0}";
        public void Dispose(){Lab.Dispose();try{Directory.Delete(root,true);}catch(IOException){}}
    }
    sealed class Registrar:IDeviceRegistrar
    {
        public int Registered,Deleted;
        public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken t)=>Task.FromResult(new RegisteredDevice("fixture-device-"+Interlocked.Increment(ref Registered),DateTimeOffset.UtcNow));
        public Task RetireAsync(RegisteredDevice d,CancellationToken t)=>Task.CompletedTask;
        public Task DeleteAsync(RegisteredDevice d,CancellationToken t){Interlocked.Increment(ref Deleted);return Task.CompletedTask;}
    }
    sealed class Verifier(long? ec,string raw):IAccountVerifier
    {
        public int Calls,ResolveAt=int.MaxValue;public List<string> Ids{get;}=[];
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken t)
        {
            Ids.Add(r.Device!.Id);if(++Calls>=ResolveAt)return Task.FromResult(new AccountVerificationResult(AccountOutcome.PasswordCorrect,Evidence:new(200,"FIXTURE_OK",IsSimulated:true)));
            var v=AppleVerdict.Classify(ec,raw);var evidence=new VerificationEvidence(200,v.Code,Reason:v.Detail){Ec=ec,Stage=0,SoftwareError=new(){Category="Protocol",ErrorType=v.Code,Reason=v.Detail,RawError=raw}};
            return Task.FromResult(new AccountVerificationResult(v.Outcome,Evidence:evidence,Retryable:AppleVerdict.IsRetryCode(v.Code)));
        }
    }
}
