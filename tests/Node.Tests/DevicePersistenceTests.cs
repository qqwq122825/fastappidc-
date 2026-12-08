using System.Diagnostics;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Node.Engine;
using Node.Contracts;
using Node.Engine.Apple;
using Node.Engine.Verification;

internal static class DevicePersistenceTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Device lifetime survives a new state-store instance",DiskRestart);
        yield return ("Stop during public-header preparation retains a zero-use provisioned device",StopDuringHeaders);
        yield return ("EOF during another worker header preparation returns unused identity",EofDuringHeaders);
        yield return ("EOF also cancels initial preparation when KeepPreparingDevices is false",()=>EofDuringHeadersMode(false));
        yield return ("Stop cancels replacement preparation even when KeepPreparingDevices is false",StopReplacementHeaders);
        yield return ("Crash recovery conservatively burns unreturned reserved credits",LostLease);
        yield return ("Devices persist exact counts and are reused across separate validation tasks",CrossTask);
        yield return ("Reserved credit hot path stays in memory and return checkpoints exact usage",MemoryHotPath);
        yield return ("Startup reclaims last-use devices after process interruption",LastUseCrash);
        yield return ("Permanent delete failure is durably quarantined and retried at startup",PersistentDeleteFailure);
        yield return ("Ordinary retries have no additional database writes",RetryNoWrites);
        yield return ("Cancellation before/after reservation cannot roll committed counts back",Cancellation);
        yield return ("Database failure prevents account admission without a busy lease leak",DatabaseFailure);
        yield return ("128 concurrent workers group4096 durable uses without losing counts",GroupCommit);
    }
    static void Check(bool ok,string reason){if(!ok)throw new InvalidOperationException(reason);}
    static async Task<DataFileView> TaskDone(DataFileWorkspace lab,string id)
    {
        var deadline=DateTime.UtcNow.AddSeconds(8);while(true){var v=lab.Get("self",id);if(v.State!="Running")return v;Check(DateTime.UtcNow<deadline,"task deadline");await Task.Delay(5);}
    }
    static async Task WaitFor(Func<bool> ready)
    {
        var deadline=DateTime.UtcNow.AddSeconds(5);while(!ready()){Check(DateTime.UtcNow<deadline,"preparation barrier deadline");await Task.Delay(5);}
    }
    static FileSimulationRequest PreparationOptions(int concurrency=1)=>new(){UseDevicePool=true,DeviceMaxUses=20,DeviceCooldownSeconds=0,Concurrency=concurrency,DelayMs=1,DeferredTimeoutLimit=0};
    static async Task StopDuringHeaders()
    {
        await using var f=new Fixture(0);f.Set("BlockHeaders",true);
        var root=Path.Combine(f.Store.Root,"task-fixture");Directory.CreateDirectory(root);var input=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(input,"fixture----MockOnly");
        var verifier=new SuccessVerifier();using var lab=new DataFileWorkspace(Path.Combine(root,"data"),f.Registrar,verifier);var ready=lab.StartLocal("self",input,true);
        var active=lab.StartSimulation("self",ready.Id,PreparationOptions());await WaitFor(()=>f.Read<int>("HeaderCalls")==1);lab.Cancel("self",active.Id);var done=await TaskDone(lab,active.Id);
        Check(done.State=="Cancelled"&&done.RowsCommitted==0&&verifier.Calls==0,"stop during headers consumed an account");
        Check(f.Registrar.Inventory() is {Provisioned:1,Registering:0},"fully provisioned unused identity was deleted/leaked");
        using(var db=new SqliteConnection("Data Source="+f.Store.LifecycleDatabasePath+";Pooling=False")){db.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT count(*) FROM device_lifetimes WHERE used=0 AND reserved_through=0 AND deleted=0";Check((long?)cmd.ExecuteScalar()==1,"unused prepared device not persisted at zero uses");}
        var registrations=f.Read<int>("LookupCalls");f.Set("BlockHeaders",false);
        var next=await TaskDone(lab,lab.StartSimulation("self",ready.Id,PreparationOptions()).Id);
        Check(next.State=="Completed"&&verifier.Calls==1&&f.Read<int>("LookupCalls")==registrations,"next task re-provisioned or failed to reuse prepared device");
    }
    sealed class SecondHeaderGate(HttpMessageHandler inner):HttpMessageHandler
    {
        readonly HttpMessageInvoker client=new(inner,false);int headers;
        public readonly TaskCompletionSource Blocked=new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            if(request.RequestUri!.AbsolutePath=="/v3/get_headers"&&Interlocked.Increment(ref headers)==2){Blocked.TrySetResult();await Task.Delay(Timeout.Infinite,token);}
            return await client.SendAsync(request,token);
        }
    }
    sealed class EofVerifier(Task wait):IAccountVerifier
    {
        public int Calls;
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken token)
        {Interlocked.Increment(ref Calls);await wait.WaitAsync(token);return new(AccountOutcome.PasswordCorrect,Evidence:new(200,"FIXTURE_OK",IsSimulated:true));}
    }
    static Task EofDuringHeaders()=>EofDuringHeadersMode(true);
    static async Task EofDuringHeadersMode(bool keepPreparing)
    {
        await using var f=new Fixture(2);using var handler=new SecondHeaderGate(f.Handler);var registrar=f.WithHandler(handler);var verifier=new EofVerifier(handler.Blocked.Task);
        var root=Path.Combine(f.Store.Root,"eof-fixture");Directory.CreateDirectory(root);var input=Path.Combine(root,"two.txt");await File.WriteAllTextAsync(input,"fixture1----MockOnly\nfixture2----MockOnly");
        using var lab=new DataFileWorkspace(Path.Combine(root,"data"),registrar,verifier);var ready=lab.StartLocal("self",input,true);var done=await TaskDone(lab,lab.StartSimulation("self",ready.Id,PreparationOptions(2) with{KeepPreparingDevices=keepPreparing}).Id);
        Check(done.State=="Completed"&&verifier.Calls==2&&done.RowsCommitted==2,"EOF produced extra/missing account verification");
        Check(registrar.Inventory() is {Provisioned:2,Registering:0},"late worker lost its unused provisioned identity");
        using var db=new SqliteConnection("Data Source="+f.Store.LifecycleDatabasePath+";Pooling=False");db.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT group_concat(used,',') FROM (SELECT used FROM device_lifetimes WHERE deleted=0 ORDER BY used)";Check((string?)cmd.ExecuteScalar()=="0,2","EOF did not retain/checkpoint the unused late-worker identity");
    }
    sealed class SwitchVerifier(Action action):IAccountVerifier
    {
        public int Calls;
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken token)
        {Interlocked.Increment(ref Calls);action();return Task.FromResult(new AccountVerificationResult(AccountOutcome.PasswordCorrect,Evidence:new(200,"FIXTURE_OK",IsSimulated:true)));}
    }
    static async Task StopReplacementHeaders()
    {
        await using var f=new Fixture(1);var verifier=new SwitchVerifier(()=>f.Set("BlockHeaders",true));
        var root=Path.Combine(f.Store.Root,"replacement-stop-fixture");Directory.CreateDirectory(root);var input=Path.Combine(root,"two.txt");await File.WriteAllTextAsync(input,"fixture1----MockOnly\nfixture2----MockOnly");
        using var lab=new DataFileWorkspace(Path.Combine(root,"data"),f.Registrar,verifier);var ready=lab.StartLocal("self",input,true);
        var options=PreparationOptions() with{KeepPreparingDevices=false,DeviceMaxUses=1};var active=lab.StartSimulation("self",ready.Id,options);
        await WaitFor(()=>f.Read<int>("HeaderCalls")==2);var watch=Stopwatch.StartNew();lab.Cancel("self",active.Id);var done=await TaskDone(lab,active.Id);
        Check(done.State=="Cancelled"&&done.RowsCommitted==1&&verifier.Calls==1,"replacement preparation consumed the next account after stop");
        Check(watch.Elapsed<TimeSpan.FromSeconds(2)&&f.Registrar.Inventory() is {Provisioned:1,Registering:0},"stop waited for the network timeout or lost its unused replacement identity");
    }
    static async Task DiskRestart()
    {
        await using var f=new Fixture();var pool=new DevicePool(f.Registrar,TimeSpan.Zero);
        var a=await pool.RentAsync(new("self","a",0),2,default);var id=a.Device.Id;await a.BeginUseAsync(default);a.CompleteUse();await a.DisposeAsync();
        var restarted=new DevicePool(f.Restart(),TimeSpan.Zero);var b=await restarted.RentAsync(new("self","b",0),2,default);Check(b.Device.Id==id&&b.Used==1,"disk reload reset lifetime count");await b.BeginUseAsync(default);b.CompleteUse();await b.DisposeAsync();Check(f.Store.InventorySlots().Count==0,"second lifetime use not deleted");
    }
    static async Task LostLease()
    {
        await using var f=new Fixture();var pool=new DevicePool(f.Registrar,TimeSpan.Zero);var a=await pool.RentAsync(new("self","lost",0),20,default);await a.BeginUseAsync(default);a.CompleteUse();
        // Simulate process loss: no return/flush/dispose of the original lease.
        var restarted=new DevicePool(f.Restart(),TimeSpan.Zero);var b=await restarted.RentAsync(new("self","restart",0),20,default);Check(b.Device.Id==a.Device.Id&&b.Used==8,"crash reused credits that might already have been consumed");await b.DisposeAsync();
    }
    static async Task LastUseCrash()
    {
        await using var f=new Fixture();var pool=new DevicePool(f.Registrar,TimeSpan.Zero);var a=await pool.RentAsync(new("self","lost-last",0),1,default);await a.BeginUseAsync(default);a.CompleteUse();
        var restarted=new DevicePool(f.Restart(),TimeSpan.Zero);var b=await restarted.RentAsync(new("self","next",0),1,default);Check(b.Device.Id!=a.Device.Id,"crash before Dispose resurrected exhausted device");await b.DisposeAsync();
    }
    sealed class AlwaysFail(IDeviceRegistrar inner):IDeviceRegistrar
    {
        public int Attempts;
        public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken t)=>inner.RegisterAsync(r,t);
        public Task RetireAsync(RegisteredDevice d,CancellationToken t)=>inner.RetireAsync(d,t);
        public Task DeleteAsync(RegisteredDevice d,CancellationToken t){Attempts++;throw new IOException("fixture locked cache");}
    }
    static async Task PersistentDeleteFailure()
    {
        await using var f=new Fixture();var reg=new AlwaysFail(f.Registrar);var pool=new DevicePool(reg,TimeSpan.Zero);var a=await pool.RentAsync(new("self","failed-delete",0),1,default);var id=a.Device.Id;await a.BeginUseAsync(default);a.CompleteUse();await a.DisposeAsync();
        Check(reg.Attempts==3&&pool.Snapshot().CleanupFailures==1,"physical deletion did not retry with a bounded budget");
        Check(f.Registrar.Inventory() is {Provisioned:0,PendingDeletion:1},"retired identity still reported as usable inventory");
        using(var db=new SqliteConnection("Data Source="+f.Store.LifecycleDatabasePath+";Pooling=False")){db.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT pending_delete FROM device_lifetimes WHERE deleted=0";Check((long?)cmd.ExecuteScalar()==1,"retirement lost before physical delete");}
        var restarted=new DevicePool(f.Restart(),TimeSpan.Zero);var b=await restarted.RentAsync(new("self","after-failure",0),1,default);Check(b.Device.Id!=id,"quarantined identity reused");await b.DisposeAsync();
    }
    static async Task RetryNoWrites()
    {
        await using var f=new Fixture();var pool=new DevicePool(f.Registrar,TimeSpan.Zero);var a=await pool.RentAsync(new("self","retries",0),1,default);await a.BeginUseAsync(default);a.CompleteUse();var before=f.Store.LifecycleMetrics;
        for(var i=0;i<5;i++){await a.BeginUseAsync(default,retry:true);a.CompleteUse();}
        var after=f.Store.LifecycleMetrics;Check(before==after&&a.Used==1,"ordinary retry spent another write/use");await a.DisposeAsync();
    }
    static async Task Cancellation()
    {
        await using var f=new Fixture();var pool=new DevicePool(f.Registrar,TimeSpan.Zero);var a=await pool.RentAsync(new("self","cancellation",0),2,default);
        using(var before=new CancellationTokenSource()){before.Cancel();try{await a.BeginUseAsync(before.Token);throw new Exception("cancel ignored");}catch(OperationCanceledException){}}
        Check(a.Used==0,"pre-admission cancellation spent a use");
        using(var after=new CancellationTokenSource()){var pending=a.BeginUseAsync(after.Token);after.Cancel();Check(await pending==1,"accepted reservation lost acknowledgement");a.CompleteUse();}
        await a.DisposeAsync();var restarted=new DevicePool(f.Restart(),TimeSpan.Zero);var b=await restarted.RentAsync(new("self","after-cancel",0),2,default);Check(b.Used==1,"cancel rolled back durable count");await b.DisposeAsync();
    }
    static async Task DatabaseFailure()
    {
        await using var f=new Fixture();var pool=new DevicePool(f.Registrar,TimeSpan.Zero);var a=await pool.RentAsync(new("self","bad-db",0),3,default);var path=f.Store.LifecycleDatabasePath;var saved=File.ReadAllBytes(path);File.WriteAllText(path,"fixture invalid sqlite bytes");
        try{try{await a.BeginUseAsync(default);throw new Exception("account admitted without a durable reservation");}catch(SqliteException){}Check(a.Used==0,"failed commit consumed in-memory use");await a.DisposeAsync();Check(pool.Snapshot().Leased==0,"failed write left lease busy");}
        finally{File.WriteAllBytes(path,saved);}
    }
    sealed class SuccessVerifier:IAccountVerifier
    {
        public int Calls;public int BlockAt;public TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken t)
        {
            if(Interlocked.Increment(ref Calls)==BlockAt){Entered.TrySetResult();await Release.Task.WaitAsync(t);}
            return new(AccountOutcome.PasswordCorrect,Evidence:new(200,"FIXTURE_OK",IsSimulated:true));
        }
    }
    static async Task CrossTask()
    {
        await using var f=new Fixture();var root=Path.Combine(f.Store.Root,"workspace-fixture");Directory.CreateDirectory(root);
        var input=Path.Combine(root,"two.txt");await File.WriteAllTextAsync(input,"fixture1----MockOnly\nfixture2----MockOnly\n");
        var verifier=new SuccessVerifier{BlockAt=2};using var lab=new DataFileWorkspace(Path.Combine(root,"data"),f.Registrar,verifier);
        var ready=lab.StartLocal("self",input,true);
        async Task<DataFileView> Done(string id)
        {
            var deadline=DateTime.UtcNow.AddSeconds(8);while(true){var v=lab.Get("self",id);if(v.State!="Running"){Check(v.State is "Completed" or "Cancelled",v.Error);return v;}Check(DateTime.UtcNow<deadline,"cross-task deadline");await Task.Delay(5);}
        }
        var options=new FileSimulationRequest{UseDevicePool=true,DeviceMaxUses=10,DeviceCooldownSeconds=0,Concurrency=1,DelayMs=1,DeferredTimeoutLimit=0};
        var active=lab.StartSimulation("self",ready.Id,options);await verifier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));lab.Cancel("self",active.Id);verifier.Release.TrySetResult();
        var first=await Done(active.Id);Check(first.State=="Cancelled","explicit stop must drain and checkpoint claimed work");
        using(var db=new SqliteConnection("Data Source="+f.Store.LifecycleDatabasePath+";Pooling=False")){db.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT used||':'||reserved_through FROM device_lifetimes WHERE deleted=0";Check((string?)cmd.ExecuteScalar()=="2:2","first task did not checkpoint exact remaining uses");}
        // v30 drops the previous task's in-memory state when a new one starts,
        // so the first task's rows are read while it is still the current task.
        var one=lab.Page("self",first.Id,"all",1,100).Rows;
        var second=await Done(lab.StartSimulation("self",ready.Id,options).Id);
        var two=lab.Page("self",second.Id,"all",1,100).Rows;
        Check(first.DeviceIdle==1&&second.DevicesReused==1&&second.DevicesRegistered==0,"second task did not reuse the in-memory pool");
        Check(one[0].DeviceId==two[0].DeviceId&&two.Select(row=>row.DeviceUsed).SequenceEqual(new[]{3,4}),"cross-task identity/count continuity lost");
    }
    static async Task MemoryHotPath()
    {
        await using var f=new Fixture();var pool=new DevicePool(f.Registrar,TimeSpan.Zero);var a=await pool.RentAsync(new("self","hot-cache",0),100,default);
        await a.BeginUseAsync(default);a.CompleteUse();var initial=f.Store.LifecycleMetrics;
        for(var i=0;i<7;i++){await a.BeginUseAsync(default);a.CompleteUse();}
        Check(f.Store.LifecycleMetrics==initial&&a.Used==8,"memory credit hot path performed disk writes");
        await a.BeginUseAsync(default);a.CompleteUse();Check(f.Store.LifecycleMetrics.Writes==initial.Writes+1,"credit boundary must reserve exactly once");
        await a.DisposeAsync();
        using var db=new SqliteConnection("Data Source="+f.Store.LifecycleDatabasePath+";Pooling=False");db.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT used||':'||reserved_through FROM device_lifetimes WHERE deleted=0";Check((string?)cmd.ExecuteScalar()=="9:9","return did not give unspent reserved credits back");
    }
    static async Task GroupCommit()
    {
        await using var f=new Fixture(128);var pool=new DevicePool(f.Registrar,TimeSpan.Zero);pool.Configure(128);
        var leases=await Task.WhenAll(Enumerable.Range(0,128).Select(i=>pool.RentAsync(new("self","group",i),100,default)));var before=f.Store.LifecycleMetrics;var watch=Stopwatch.StartNew();
        await Task.WhenAll(leases.Select(async lease=>{for(var i=0;i<32;i++){await lease.BeginUseAsync(default);lease.CompleteUse();}}));watch.Stop();var after=f.Store.LifecycleMetrics;
        Check(leases.All(l=>l.Used==32),"concurrent count loss");Check(after.Writes-before.Writes==512&&after.Transactions-before.Transactions<256,"durable writes were not grouped");
        Console.WriteLine($"DB_GROUP_COMMIT workers=128 uses=4096 writes={after.Writes-before.Writes} commits={after.Transactions-before.Transactions} elapsedMs={watch.Elapsed.TotalMilliseconds:F2}; synthetic metadata only, NOT network throughput");
        await Task.WhenAll(leases.Select(lease=>lease.DisposeAsync().AsTask()));
        // Verify exact persisted values through a fresh connection, not the RAM cache.
        using var db=new SqliteConnection("Data Source="+f.Store.LifecycleDatabasePath+";Pooling=False");db.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT count(*) FROM device_lifetimes WHERE used=32";Check((long?)cmd.ExecuteScalar()==128,"SQLite rows differ from acknowledged memory counters");
    }
    sealed class Fixture:IAsyncDisposable
    {
        readonly IAsyncDisposable fixture;readonly AppleVerificationSettings settings;readonly HttpMessageHandler handler;
        public AppleDeviceRegistrar Registrar{get;}public AppleDeviceStateStore Store{get;}
        public Fixture(int count=1)
        {
            var type=typeof(DeviceInventoryTests).GetNestedType("Fixture",BindingFlags.NonPublic)!;fixture=(IAsyncDisposable)Activator.CreateInstance(type,[count])!;
            object Read(string field)=>type.GetField(field,BindingFlags.Public|BindingFlags.Instance)!.GetValue(fixture)!;
            Registrar=(AppleDeviceRegistrar)Read("Registrar");Store=(AppleDeviceStateStore)Read("Store");settings=(AppleVerificationSettings)Read("Settings");handler=(HttpMessageHandler)Read("Handler");
        }
        public HttpMessageHandler Handler=>handler;
        public void Set(string name,object value)=>fixture.GetType().GetField(name)!.SetValue(fixture,value);
        public T Read<T>(string name)=>(T)fixture.GetType().GetField(name)!.GetValue(fixture)!;
        public AppleDeviceRegistrar WithHandler(HttpMessageHandler value)=>new(new AppleAnisetteClient(settings,Store,new HttpClient(value),new HttpClient(value)));
        public AppleDeviceRegistrar Restart()=>new(new AppleAnisetteClient(settings,new AppleDeviceStateStore(Store.Root),new HttpClient(handler),new HttpClient(handler)));
        public async ValueTask DisposeAsync(){await fixture.DisposeAsync();try{Directory.Delete(Store.Root,true);}catch(IOException){}}
    }
}
