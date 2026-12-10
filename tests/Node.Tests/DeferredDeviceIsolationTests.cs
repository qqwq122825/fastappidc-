using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Apple;
using Node.Engine.Verification;

internal static class DeferredDeviceIsolationTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Deferred phase preserves all original identity files while provisioning a fresh device",PreservesOriginals);
        yield return ("Fresh-device rent bypasses idle pool and registrar cache without deleting either",FreshRent);
        yield return ("Deferred header failure retries the worker's own new identity, not original devices",HeaderRetry);
        yield return ("Cancellation during fresh registration returns unused new identity without deleting originals",StopDuringHeaders);
        yield return ("Original persistent identities survive deferred validation while next-task RAM is recreated",NextTask);
        yield return ("Normal rentals retain default cache reuse and exact lifetime counts",NormalRent);
    }
    static void Check(bool ok,string reason){if(!ok)throw new InvalidOperationException(reason);}
    static async Task WaitFor(Func<bool> ready){var until=DateTime.UtcNow.AddSeconds(5);while(!ready()){Check(DateTime.UtcNow<until,"fixture barrier deadline");await Task.Delay(5);}}
    static async Task<DataFileView> Done(DataFileWorkspace lab,string id){var until=DateTime.UtcNow.AddSeconds(10);while(true){var v=lab.Get("self",id);if(v.State!="Running"){Check(v.State is "Completed" or "Cancelled",v.Error);return v;}Check(DateTime.UtcNow<until,"task deadline");await Task.Delay(5);}}
    static FileSimulationRequest Options()=>new(){UseDevicePool=true,DeviceMaxUses=100,PublicHeaderReuse=15,DeviceCooldownSeconds=0,Concurrency=2,DelayMs=1,ProxyRetryCount=1,ProxyTimeoutSeconds=10,DeferredTimeoutLimit=5,ValidateRowFormat=false};
    sealed class Run:IAsyncDisposable
    {
        public readonly Fixture Fixture=new(4);public readonly Recorder Reg;public readonly Verifier Verify=new();public readonly DataFileWorkspace Lab;public readonly DataFileView Ready;
        public Run(){Reg=new(Fixture);var input=Path.Combine(Fixture.Store.Root,"input.txt");File.WriteAllText(input,"first----MockOnly\nsecond----MockOnly\nthird----MockOnly");Lab=new(Path.Combine(Fixture.Store.Root,"workspace"),Reg,Verify);Ready=Lab.StartLocal("self",input,true);}
        public string Start()=>Lab.StartSimulation("self",Ready.Id,Options()).Id;
        public async ValueTask DisposeAsync(){Verify.Release.TrySetResult();Fixture.Set("BlockHeaders",false);Fixture.Read<TaskCompletionSource>("HeaderGate").TrySetResult();Lab.Dispose();await Fixture.DisposeAsync();}
    }
    static async Task PreservesOriginals()
    {
        await using var run=new Run();run.Verify.HoldDeferred=true;var id=run.Start();await run.Verify.DeferredStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var preserved=run.Fixture.Preserved();var fresh=run.Verify.DeferredIds.All(id=>!run.Fixture.OriginalIds.Contains(id));var lookup=run.Fixture.Read<int>("LookupCalls");var flags=run.Reg.FreshFlags.ToArray();var view=run.Lab.DevicePoolState();
        Console.WriteLine($"OBS during-deferred originals-preserved={preserved} fresh-identity={fresh} provisioning-lookups={lookup} force-new-flags={string.Join(',',flags)} total={view.TotalDevices} leased={view.LeasedDevices}");
        run.Verify.Release.TrySetResult();var done=await Done(run.Lab,id);Console.WriteLine($"OBS after-deferred originals-preserved={run.Fixture.Preserved()} original-deletes={run.Reg.Deleted.Count(id=>run.Fixture.OriginalIds.Contains(id))} fresh-deletes={run.Reg.Deleted.Count(id=>!run.Fixture.OriginalIds.Contains(id))} state={done.State}");
        Check(preserved&&run.Fixture.Preserved()&&fresh&&lookup==1&&flags.All(x=>x)&&flags.Length==1,"second phase deleted/borrowed originals instead of independently provisioning");
        Check(run.Reg.Deleted.All(id=>!run.Fixture.OriginalIds.Contains(id))&&run.Reg.Deleted.Count==1,"cleanup was not restricted to the new one-use identity");
    }
    static async Task FreshRent()
    {
        await using var f=new Fixture(2);var reg=new Recorder(f);var pool=new DevicePool(reg,TimeSpan.Zero);var old=await pool.RentAsync(new("self","first",0),100,default);var oldId=old.Device.Id;old.BeginUse();old.CompleteUse();await old.DisposeAsync();
        var request=new DeviceRegistrationRequest("self","fresh",0,PublicHeaderReuse:1);request.GetType().GetProperty("ForceNewIdentity")?.SetValue(request,true);
        var fresh=await pool.RentAsync(request,1,default);var freshId=fresh.Device.Id;fresh.BeginUse();fresh.CompleteUse();await fresh.DisposeAsync();
        Console.WriteLine($"OBS direct-fresh original-preserved={f.Preserved()} original-idle={pool.Snapshot().Idle} new-identity={!f.OriginalIds.Contains(freshId)} provisioning-lookups={f.Read<int>("LookupCalls")}");
        Check(f.Preserved()&&pool.Snapshot().Idle==1&&!f.OriginalIds.Contains(freshId)&&f.Read<int>("LookupCalls")==1,"fresh rent mutated idle lease limit, deleted originals or borrowed registrar cache");
        var next=await pool.RentAsync(new("self","next",0),100,default);Check(next.Device.Id==oldId&&next.Used==1,"original idle lease/count did not survive fresh rent");await next.DisposeAsync();
    }
    static async Task HeaderRetry()
    {
        await using var run=new Run();run.Reg.FailFirstFreshHeader=true;var done=await Done(run.Lab,run.Start());
        var requests=run.Reg.FreshRequests.ToArray();object Scope(DeviceRegistrationRequest r)=>r.GetType().GetProperty("FreshPreparationScope")?.GetValue(r)??r;Console.WriteLine($"OBS header-retry originals-preserved={run.Fixture.Preserved()} fresh-register-attempts={requests.Length} same-request-scope={requests.Length>=2&&ReferenceEquals(Scope(requests[0]),Scope(requests[1]))} provisioning-lookups={run.Fixture.Read<int>("LookupCalls")} prep-failures={done.DevicePreparationFailures}");
        Check(done.State=="Completed"&&done.DeferredRetriesResolved==1&&run.Fixture.Preserved(),"header retry stopped task or erased original files");
        Check(requests.Length==2&&ReferenceEquals(Scope(requests[0]),Scope(requests[1]))&&run.Fixture.Read<int>("LookupCalls")==1,"header retry created more identities or borrowed unrelated cache instead of retrying own new preparation");
        Check(run.Reg.Deleted.All(id=>!run.Fixture.OriginalIds.Contains(id)),"header failure deleted original identity");
    }
    static async Task StopDuringHeaders()
    {
        await using var f=new Fixture(2);var reg=new Recorder(f);var pool=new DevicePool(reg,TimeSpan.Zero);
        var old=await pool.RentAsync(new("self","primary",0),100,default);old.BeginUse();old.CompleteUse();await old.DisposeAsync();
        reg.BlockFreshHeaders=true;using var cancel=new CancellationTokenSource();
        var request=new DeviceRegistrationRequest("self","fresh-cancel",0,PublicHeaderReuse:1);request.GetType().GetProperty("ForceNewIdentity")?.SetValue(request,true);
        var preparing=pool.RentAsync(request,1,cancel.Token);await reg.FreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));await WaitFor(()=>f.Read<int>("HeaderCalls")>reg.HeadersBeforeFresh);
        cancel.Cancel();var cancelled=false;
        try{await preparing;}catch(OperationCanceledException){cancelled=true;}
        finally{f.Set("BlockHeaders",false);f.Read<TaskCompletionSource>("HeaderGate").TrySetResult();}
        var view=pool.Snapshot();Console.WriteLine($"OBS cancelled-fresh cancelled={cancelled} originals-preserved={f.Preserved()} original-idle={view.Idle} leased={view.Leased} registering={view.Registering} provisioned={f.Registrar.Inventory().Provisioned}");
        Check(cancelled&&f.Preserved()&&view.Idle==1&&view.Leased==0&&view.Registering==0&&f.Registrar.Inventory().Provisioned==3,"cancelled fresh preparation deleted original pool/files or discarded the provisioned unused new identity");
    }
    static async Task NextTask()
    {
        await using var run=new Run();var first=await Done(run.Lab,run.Start());var lookups=run.Fixture.Read<int>("LookupCalls");
        var second=await Done(run.Lab,run.Start());var rows=run.Lab.Page("self",second.Id,"all",1,100).Rows;
        Console.WriteLine($"OBS next-task originals-preserved={run.Fixture.Preserved()} reused={second.DevicesReused} new-registrations={second.DevicesRegistered} provisioning-delta={run.Fixture.Read<int>("LookupCalls")-lookups}");
        Check(first.DeferredRetriesResolved==1&&second.State=="Completed"&&run.Fixture.Preserved()&&rows.All(row=>run.Fixture.OriginalIds.Contains(row.DeviceId)),"next task lost original pool or reused second-phase throwaway device");
        Check(second.DevicesReused==0&&second.DevicesRegistered==2&&run.Fixture.Read<int>("LookupCalls")==lookups,"RAM recreation must not provision replacements or erase the original persistent identities");
    }
    static async Task NormalRent()
    {
        await using var f=new Fixture(2);var reg=new Recorder(f);var pool=new DevicePool(reg,TimeSpan.Zero);var a=await pool.RentAsync(new("self","a",0),100,default);var id=a.Device.Id;a.BeginUse();a.CompleteUse();await a.DisposeAsync();var b=await pool.RentAsync(new("self","b",0),100,default);
        Console.WriteLine($"OBS normal-reuse same-id={id==b.Device.Id} used={b.Used} provisioning-lookups={f.Read<int>("LookupCalls")} originals-preserved={f.Preserved()}");
        Check(id==b.Device.Id&&b.Used==1&&f.Read<int>("LookupCalls")==0&&f.Preserved(),"normal default rental reuse changed");await b.DisposeAsync();
    }
    sealed class Verifier:IAccountVerifier
    {
        readonly ConcurrentDictionary<long,int> calls=new();public readonly ConcurrentQueue<string> DeferredIds=[];
        public bool HoldDeferred;public readonly TaskCompletionSource DeferredStarted=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken token)
        {
            var n=calls.AddOrUpdate(r.Record.LineNumber,1,(_,old)=>old+1);
            if(r.Record.LineNumber==1&&n<=2)return new(AccountOutcome.Timeout,Evidence:new(200,"APPLE_TRY_AGAIN",IsSimulated:true),Retryable:true);
            if(r.Record.LineNumber==1&&n==3){DeferredIds.Enqueue(r.Device!.Id);DeferredStarted.TrySetResult();if(HoldDeferred)await Release.Task.WaitAsync(token);}
            return new(AccountOutcome.PasswordCorrect,Evidence:new(200,"FIXTURE_OK",IsSimulated:true));
        }
    }
    sealed class Recorder(Fixture f):IDeviceRegistrar,IDeviceInventorySource
    {
        public bool FailFirstFreshHeader,BlockFreshHeaders;int freshCalls;public int HeadersBeforeFresh;
        public readonly ConcurrentQueue<bool> FreshFlags=[];public readonly ConcurrentQueue<DeviceRegistrationRequest> FreshRequests=[];public readonly ConcurrentQueue<string> Deleted=[];
        public readonly TaskCompletionSource FreshEntered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken token)
        {
            var deferred=r.PublicHeaderReuse==1;
            if(deferred)
            {
                var n=Interlocked.Increment(ref freshCalls);FreshFlags.Enqueue((bool?)r.GetType().GetProperty("ForceNewIdentity")?.GetValue(r)??false);FreshRequests.Enqueue(r);
                HeadersBeforeFresh=f.Read<int>("HeaderCalls");f.Set("FailHeaders",FailFirstFreshHeader&&n==1);f.Set("BlockHeaders",BlockFreshHeaders);FreshEntered.TrySetResult();
            }
            try{return await f.Registrar.RegisterAsync(r,token);}finally{if(deferred)f.Set("FailHeaders",false);}
        }
        public Task RetireAsync(RegisteredDevice d,CancellationToken token)=>f.Registrar.RetireAsync(d,token);
        public Task DeleteAsync(RegisteredDevice d,CancellationToken token){Deleted.Enqueue(d.Id);return f.Registrar.DeleteAsync(d,token);}
        public Task DiscardRegistrationAsync(DeviceRegistrationRequest r,CancellationToken token)=>f.Registrar.DiscardRegistrationAsync(r,token);
        public DeviceInventorySnapshot Inventory()=>f.Registrar.Inventory();
    }
    sealed class Fixture:IAsyncDisposable
    {
        readonly IAsyncDisposable fixture;readonly Dictionary<string,string> fingerprints=[];
        public AppleDeviceStateStore Store{get;}public AppleDeviceRegistrar Registrar{get;}public HashSet<string> OriginalIds{get;}=[];
        public Fixture(int count)
        {
            var type=typeof(DeviceInventoryTests).GetNestedType("Fixture",BindingFlags.NonPublic)!;fixture=(IAsyncDisposable)Activator.CreateInstance(type,[count])!;
            Store=Read<AppleDeviceStateStore>("Store");Registrar=Read<AppleDeviceRegistrar>("Registrar");
            foreach(var entry in Store.InventorySlots())
            {
                OriginalIds.Add(Store.LoadOrCreate(entry.Slot).DeviceId);
                foreach(var name in new[]{"anisette-v3.json","device-profile.json"}){var path=Path.Combine(Store.Root,entry.Slot,name);fingerprints[path]=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));}
            }
        }
        public T Read<T>(string name)=>(T)fixture.GetType().GetField(name)!.GetValue(fixture)!;
        public void Set(string name,object value)=>fixture.GetType().GetField(name)!.SetValue(fixture,value);
        public bool Preserved()=>fingerprints.All(pair=>File.Exists(pair.Key)&&Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pair.Key)))==pair.Value);
        public async ValueTask DisposeAsync(){await fixture.DisposeAsync();try{Directory.Delete(Store.Root,true);}catch(IOException){}}
    }
}
