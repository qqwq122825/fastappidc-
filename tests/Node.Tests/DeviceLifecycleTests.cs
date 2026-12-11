using System.Collections.Concurrent;
using System.Diagnostics;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;

internal static class DeviceLifecycleTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Exhausted device is deleted rather than cached",DeleteExhausted);
        yield return ("Last use stays alive across repeated account retries",LastUseRetries);
        yield return ("Thrown timeout retries keep last-use identity",ThrownTimeoutRetries);
        yield return ("Retry exhaustion deletes only after final attempt",RetryExhaustion);
        yield return ("Next account gets a new device after last-use retries",NextAccount);
        yield return ("Task-local RAM pool is released without deleting under-limit persistent identities",UnderLimit);
        yield return ("Stop drains last-use retry before deletion",StopDuringRetry);
        yield return ("Lowering the limit deletes an already exhausted idle device",LowerLimit);
        yield return ("Last-use retry honors completion cooldown",RetryCooldown);
    }
    static void Check(bool ok,string reason){if(!ok)throw new InvalidOperationException(reason);}
    static FileSimulationRequest Options(int max=1,int retries=3,int cooldown=0)=>new(){UseDevicePool=true,DeviceMaxUses=max,DeviceCooldownSeconds=cooldown,Concurrency=1,DelayMs=1,ProxyRetryCount=retries,DeferredTimeoutLimit=0,ValidateRowFormat=false};
    static async Task<DataFileView> Done(DataFileWorkspace lab,string id)
    {
        var end=DateTime.UtcNow.AddSeconds(10);
        while(true){var view=lab.Get("self",id);if(view.State!="Running"){Check(view.State is "Completed" or "Cancelled","unexpected final state: "+view.State+" "+view.Error);return view;}Check(DateTime.UtcNow<end,"task deadline");await Task.Delay(5);}
    }
    sealed class Fixture:IDisposable
    {
        readonly string root=Path.Combine(Path.GetTempPath(),"device-lifecycle-"+Guid.NewGuid().ToString("N"));
        public Registrar Reg{get;}=new();public Verifier Verify{get;}=new();public DataFileWorkspace Lab{get;}public DataFileView Ready{get;}
        public Fixture(int rows=1){Directory.CreateDirectory(root);var path=Path.Combine(root,"rows.txt");File.WriteAllLines(path,Enumerable.Range(1,rows).Select(i=>$"fixture{i}----MockOnly"));Lab=new(Path.Combine(root,"data"),Reg,Verify);Ready=Lab.StartLocal("self",path,true);}
        public Task<DataFileView> Run(FileSimulationRequest options)=>Done(Lab,Lab.StartSimulation("self",Ready.Id,options).Id);
        public void Dispose(){Lab.Dispose();try{Directory.Delete(root,true);}catch(IOException){}}
    }
    sealed class Registrar:IDeviceRegistrar
    {
        int next;readonly Queue<RegisteredDevice> cached=[];
        public int Registered,Deleted,Retired;
        public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken t){lock(cached){Registered++;return Task.FromResult(cached.TryDequeue(out var d)?d:new RegisteredDevice("device-"+(++next),DateTimeOffset.UtcNow));}}
        public Task RetireAsync(RegisteredDevice d,CancellationToken t){lock(cached){Retired++;cached.Enqueue(d);}return Task.CompletedTask;}
        public Task DeleteAsync(RegisteredDevice d,CancellationToken t){lock(cached)Deleted++;return Task.CompletedTask;}
    }
    sealed class Verifier:IAccountVerifier
    {
        public int Calls;public ConcurrentQueue<string> Ids{get;}=[];public Func<int,AccountVerificationRequest,CancellationToken,Task<AccountVerificationResult>> Reply=(n,r,t)=>Task.FromResult(Ok());
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken t){Ids.Enqueue(r.Device!.Id);return Reply(Interlocked.Increment(ref Calls),r,t);}
    }
    static AccountVerificationResult Ok()=>new(AccountOutcome.PasswordCorrect,Evidence:new(200,"FIXTURE_OK",IsSimulated:true));
    static AccountVerificationResult Timeout()=>new(AccountOutcome.Timeout,Evidence:new(null,"NET_TIMEOUT",IsSimulated:true){IsTimeout=true},Retryable:true,Recovery:RecoveryAction.ReplaceIpAndDevice);
    static string Stats(Fixture f,DataFileView done)=>$"state={done.State} registered={f.Reg.Registered} deleted={f.Reg.Deleted} retired={f.Reg.Retired} calls={f.Verify.Calls} identities={f.Verify.Ids.Distinct().Count()} uses={done.DeviceUsesStarted}";
    static async Task DeleteExhausted()
    {
        var r=new Registrar();var pool=new DevicePool(r,TimeSpan.Zero);var l=await pool.RentAsync(new("self","one",0),1,default);l.BeginUse();l.CompleteUse();await l.DisposeAsync();await l.DisposeAsync();
        Console.WriteLine($"OBS exhausted deleted={r.Deleted} retired={r.Retired} idle={pool.Snapshot().Idle}");Check(r.Deleted==1&&r.Retired==0&&pool.Snapshot().Idle==0,"exhausted identity was returned to persistent cache");
    }
    static async Task LastUseRetries()
    {
        using var f=new Fixture();var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Verify.Reply=async(n,r,t)=>{if(n==2){started.SetResult();await release.Task.WaitAsync(t);}return n<=2?Timeout():Ok();};
        var running=f.Lab.StartSimulation("self",f.Ready.Id,Options());await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var kept=f.Reg.Registered==1&&f.Reg.Deleted==0&&f.Verify.Ids.Distinct().Count()==1;
        Console.WriteLine($"OBS during-retry registered={f.Reg.Registered} deleted={f.Reg.Deleted} identities={f.Verify.Ids.Distinct().Count()}");release.SetResult();var done=await Done(f.Lab,running.Id);Console.WriteLine("OBS retry-done "+Stats(f,done));
        Check(kept&&f.Reg.Registered==1&&f.Reg.Deleted==1&&f.Verify.Calls==3&&done.DeviceUsesStarted==1,"retry changed/deleted identity or spent another logical use");
        Check(f.Lab.Page("self",done.Id,"all",1,100).Rows.Single().DeviceUsed==1,"row use count exceeds limit");
    }
    static async Task ThrownTimeoutRetries()
    {
        using var f=new Fixture();f.Verify.Reply=(n,r,t)=>n<=2?Task.FromException<AccountVerificationResult>(new TimeoutException("fixture account deadline")):Task.FromResult(Ok());var done=await f.Run(Options());Console.WriteLine("OBS thrown-timeout "+Stats(f,done));
        Check(f.Reg.Registered==1&&f.Reg.Deleted==1&&f.Verify.Ids.Distinct().Count()==1&&done.Counts["PasswordCorrect"]==1&&done.DeviceUsesStarted==1,"exception retry did not preserve last-use device");
    }
    static async Task RetryExhaustion()
    {
        using var f=new Fixture();f.Verify.Reply=(n,r,t)=>Task.FromResult(Timeout());var done=await f.Run(Options(retries:2));Console.WriteLine("OBS retry-exhausted "+Stats(f,done));
        Check(f.Reg.Registered==1&&f.Reg.Deleted==1&&f.Verify.Calls==3&&done.Counts["Timeout"]==1&&done.DeviceUsesStarted==1,"final timeout lifecycle incorrect");
    }
    static async Task NextAccount()
    {
        using var f=new Fixture(2);f.Verify.Reply=(n,r,t)=>Task.FromResult(n==1?Timeout():Ok());var done=await f.Run(Options());var ids=f.Verify.Ids.ToArray();Console.WriteLine("OBS next-account "+Stats(f,done));
        Check(ids.Length==3&&ids[0]==ids[1]&&ids[1]!=ids[2]&&f.Reg.Registered==2&&f.Reg.Deleted==2&&done.DeviceUsesStarted==2,"next account reused an exhausted physical identity");
    }
    static async Task UnderLimit()
    {
        using var f=new Fixture();var first=await f.Run(Options(max:3));var before=f.Reg.Deleted;var second=await f.Run(Options(max:3));Console.WriteLine($"OBS under-limit first-deleted={before} "+Stats(f,second));
        Check(before==0&&first.DeviceIdle==1&&second.DevicesReused==1&&second.DevicesRegistered==0&&f.Reg.Registered==1&&f.Reg.Deleted==0,"kept pool must serve the next task without deleting under-limit identities");
    }
    static async Task StopDuringRetry()
    {
        using var f=new Fixture();var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Verify.Reply=async(n,r,t)=>{if(n==1)return Timeout();started.SetResult();await release.Task.WaitAsync(t);return Ok();};var running=f.Lab.StartSimulation("self",f.Ready.Id,Options());await started.Task.WaitAsync(TimeSpan.FromSeconds(5));f.Lab.Cancel("self",running.Id);var before=f.Reg.Deleted;release.SetResult();var done=await Done(f.Lab,running.Id);Console.WriteLine($"OBS stop before-deleted={before} "+Stats(f,done));
        Check(before==0&&done.State=="Cancelled"&&f.Reg.Registered==1&&f.Reg.Deleted==1&&done.DeviceLeased==0,"stop deleted active retry or leaked exhausted device");
    }
    static async Task LowerLimit()
    {
        var r=new Registrar();var pool=new DevicePool(r,TimeSpan.Zero);var a=await pool.RentAsync(new("self","a",0),3,default);var id=a.Device.Id;for(var i=0;i<2;i++){a.BeginUse();a.CompleteUse();}await a.DisposeAsync();var b=await pool.RentAsync(new("self","b",0),1,default);Console.WriteLine($"OBS lower-limit deleted={r.Deleted} same-id={id==b.Device.Id}");var ok=r.Deleted==1&&id!=b.Device.Id;await b.DisposeAsync();Check(ok,"lowered limit put exhausted identity back in registrar cache");
    }
    static async Task RetryCooldown()
    {
        using var f=new Fixture();var starts=new List<long>();f.Verify.Reply=(n,r,t)=>{starts.Add(Stopwatch.GetTimestamp());return Task.FromResult(n==1?Timeout():Ok());};var done=await f.Run(Options(cooldown:1));var waited=Stopwatch.GetElapsedTime(starts[0],starts[1]).TotalMilliseconds>=1000;Console.WriteLine($"OBS retry-cooldown waited-at-least-1s={waited} "+Stats(f,done));
        Check(waited&&f.Reg.Registered==1&&f.Reg.Deleted==1&&done.DeviceUsesStarted==1,"retry bypassed cooldown or replaced last-use device");
    }
}
