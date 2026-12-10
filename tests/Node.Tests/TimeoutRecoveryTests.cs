using OfflineFixtures;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Apple;
using Node.Engine.Verification;

internal static class TimeoutRecoveryTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Business timeout keeps the pool entry but retries on another healthy IP",()=>Run(false));
        yield return ("Device-marked business timeout keeps device until use limit and switches IP without deleting either entry",()=>Run(true));
        yield return ("Multi-IP mode keeps a 503 business-timeout entry and retries on another pooled IP",MultiIpModeKeepsBusinessRetry);
        yield return ("Retryable header failure changes only the entry and preserves device/header generation",PublicHeaderFailureKeepsDevice);
        yield return ("Final timeout in debug mode never reads a disposed proxy lease",FinalTimeout);
        yield return ("Configured retry budget is really spent on an Apple business timeout and shown on the row",RetryBudgetSpent);
        yield return ("EC:-332000 spends the current retry budget and retains raw reason only in debug",Ec332000RetryBudget);
        yield return ("EC:-22405 spends the current retry budget and retains raw reason only in debug",Ec22405RetryBudget);
        yield return ("EC:-22404 spends the timeout retry budget and obeys raw-reason debug policy",Ec22404RetryBudget);
        yield return ("EC:-3000303 stays Other and does not spend either retry queue",Ec3000303StaysOther);
        yield return ("Exhausted first-stage timeout is queued then resolved with a fresh one-use device and public header",DeferredTimeoutResolves);
    }

    private static async Task MultiIpModeKeepsBusinessRetry()
    {
        var root=Path.Combine(Path.GetTempPath(),"timeout-multi-ip-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        await using var first=new SocksFixture();await using var replacement=new SocksFixture();
        var verifier=new Verifier(false);using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new Registrar(),verifier);
        var ready=lab.StartLocal("self",source,true);
        var running=lab.StartSimulation("self",ready.Id,new()
        {
            LowIpMode=false,UseProxyFlow=true,UseDevicePool=true,PublicHeadersThroughProxy=true,
            DeviceCooldownSeconds=0,Concurrency=2,DelayMs=1,ProxyRetryCount=1,ProxyTimeoutSeconds=10,ValidateRowFormat=false
        },[new(){Address=first.Address,ProxyKind=ProxyKind.Socks5},new(){Address=replacement.Address,ProxyKind=ProxyKind.Socks5}]);
        var done=await Wait(lab,running.Id);
        Check(done.State=="Completed"&&done.Counts["PasswordCorrect"]==1,"multi-IP business retry completes on another pooled IP");
        Check(done.ProxyPoolTarget==2&&done.ProxyPoolEvicted==0,"503 business timeout must not delete the previous IP in multi-IP mode");
        Check(verifier.Proxies.Count==2&&verifier.Proxies.Distinct(StringComparer.OrdinalIgnoreCase).Count()==2,"multi-IP retry uses another retained entry");
    }

    private static async Task PublicHeaderFailureKeepsDevice()
    {
        var root=Path.Combine(Path.GetTempPath(),"header-recovery-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        await using var first=new SocksFixture();await using var second=new SocksFixture();
        var registrar=new Registrar();var verifier=new HeaderFailureVerifier();using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),registrar,verifier);
        var ready=lab.StartLocal("self",source,true);
        var running=lab.StartSimulation("self",ready.Id,new(){UseProxyFlow=true,UseDevicePool=true,PublicHeadersThroughProxy=true,DeviceCooldownSeconds=0,Concurrency=1,DelayMs=1,ProxyRetryCount=3,ProxyTimeoutSeconds=10,ValidateRowFormat=false},[new(){Address=first.Address},new(){Address=second.Address}]);
        var done=await Wait(lab,running.Id);
        Check(done.State=="Completed"&&done.Counts["PasswordCorrect"]==1,"header recovery completes");
        Check(done.ProxyPoolEvicted==0,"a retryable header failure must not delete an entry just to change routes");
        Check(registrar.Registered==1&&registrar.Deleted==0&&registrar.Rebound==0,"public-header error must not force refresh/replacement of usable state");
        Check(verifier.Devices.Distinct(StringComparer.Ordinal).Count()==1&&verifier.Proxies.Distinct(StringComparer.OrdinalIgnoreCase).Count()==2,"same device retries through a different IP");
    }

    private static async Task Run(bool replaceDevice)
    {
        var root=Path.Combine(Path.GetTempPath(),"timeout-recovery-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        await using var first=new SocksFixture();await using var second=new SocksFixture();
        var registrar=new Registrar();var verifier=new Verifier(replaceDevice);
        using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),registrar,verifier);
        var ready=lab.StartLocal("self",source,true);
        var running=lab.StartSimulation("self",ready.Id,new()
        {
            UseProxyFlow=true,UseDevicePool=true,PublicHeadersThroughProxy=true,PublicHeaderReuse=15,
            DeviceCooldownSeconds=0,Concurrency=1,DelayMs=1,ProxyRetryCount=1,ProxyTimeoutSeconds=10,
            ValidateRowFormat=false
        },[new(){Address=first.Address},new(){Address=second.Address}]);
        var done=await Wait(lab,running.Id);
        Check(done.State=="Completed"&&done.Counts["PasswordCorrect"]==1,"retry must complete through another retained healthy route");
        Check(lab.Page("self",done.Id,"all",1,100).Rows.Single().TimeoutCount==1,"successful retry retains one observed timeout");
        Check(verifier.Proxies.Count==2&&verifier.Proxies.Distinct(StringComparer.OrdinalIgnoreCase).Count()==2,"business timeout must retry on another healthy IP");
        Check(done.ProxyHandshakeAttempts==2&&done.ProxyHandshakeSucceeded==2,"both retained entries require their own SOCKS5 handshake");
        Check(done.BusinessTimeouts==1&&done.ProxyEntryFailures==0&&done.ProxyPoolEvicted==0,"business timeout may briefly cool but must not delete either IP");
        if(replaceDevice)
        {
            Check(registrar.Registered==1&&registrar.Deleted==0&&registrar.Rebound==0,"device-marked timeout must preserve device and headers until their actual limits");
            Check(verifier.Devices.Distinct(StringComparer.Ordinal).Count()==1,"retry must keep the same device identity");
        }
        else
        {
            Check(registrar.Registered==1&&registrar.Deleted==0&&registrar.Rebound==0,"ordinary timeout must only move the route, without forced headers");
            Check(verifier.Devices.Distinct(StringComparer.Ordinal).Count()==1,"ordinary timeout must retain device identity");
        }
    }

    private static async Task RetryBudgetSpent()
    {
        var root=Path.Combine(Path.GetTempPath(),"retry-budget-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        var verifier=new TryAgainVerifier();
        using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new Registrar(),verifier);
        var ready=lab.StartLocal("self",source,true);
        var running=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1,ProxyRetryCount=3,ValidateRowFormat=false});
        var done=await Wait(lab,running.Id);var row=lab.Page("self",done.Id,"all",1,100).Rows.Single();
        Check(verifier.Calls==21,"first stage plus the end queue must continue until timeout count 20: "+verifier.Calls);
        Check(row.Status=="Timeout"&&row.BusinessCode=="APPLE_TRY_AGAIN"&&row.Reason.Contains("Try again"),"business try-again stays an explicit timeout result");
        Check(row.TimeoutCount==20,"the end queue must stop at the explicit timeout ceiling 20: "+row.TimeoutCount);
        Check(done.BusinessTimeouts==21,"all first-stage and end-queue attempts count as business timeouts: "+done.BusinessTimeouts);
        Check(done.DeferredTimeoutsQueued==1&&done.DeferredRetriesCompleted==1&&done.DeferredRetriesResolved==0&&done.DeferredRetryPhase=="末尾重试完成","end-queue counters are visible");
        var budget=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1,ProxyRetryCount=0,ValidateRowFormat=false,DeferredTimeoutLimit=0});
        var none=await Wait(lab,budget.Id);var plain=lab.Page("self",none.Id,"all",1,100).Rows.Single();
        Check(plain.TimeoutCount==0,"retry budget 0 spends no retry and shows none: "+plain.TimeoutCount);
    }

    private static async Task Ec332000RetryBudget()
        =>await TransientEcRetryBudget(-332000,AppleVerdict.TransientRetryCode);

    private static async Task Ec22404RetryBudget()
        =>await TransientEcRetryBudget(-22404,AppleVerdict.RequestNotCompletedRetryCode,"This request could not be completed.");

    private static async Task Ec22405RetryBudget()
        =>await TransientEcRetryBudget(-22405,AppleVerdict.CannotCompleteRetryCode,"This Action Cannot Be Completed");

    private static async Task TransientEcRetryBudget(long ec,string expectedCode,string rawReason="Error Description not available")
    {
        foreach(var debug in new[]{false,true})
        {
        var root=Path.Combine(Path.GetTempPath(),"transient-ec-retry-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        var verifier=new TransientEcVerifier(ec,rawReason);using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new Registrar(),verifier);
        var ready=lab.StartLocal("self",source,true);
        var running=lab.StartSimulation("self",ready.Id,new(){DebugMode=debug,Concurrency=1,DelayMs=1,ProxyRetryCount=3,ValidateRowFormat=false});
        var done=await Wait(lab,running.Id);var row=lab.Page("self",done.Id,"all",1,100).Rows.Single();
        Check(verifier.Calls==21,$"EC:{ec} must continue in the end queue until timeout count 20: "+verifier.Calls);
        Check(row.Status=="Timeout"&&row.BusinessCode==expectedCode,$"final EC:{ec} remains an explicit timeout result");
        Check(row.TimeoutCount==20&&done.BusinessTimeouts==21,$"EC:{ec} end-queue retry counters are not lost");
        Check(done.DeferredTimeoutsQueued==1&&done.DeferredRetriesCompleted==1&&done.DeferredRetriesResolved==0,$"EC:{ec} end-queue state is visible");
        Check(row.AppleRawReason==(debug?rawReason:""),$"Apple raw EC:{ec} retention must follow DebugMode={debug}: "+row.AppleRawReason);
        }
    }

    private static async Task Ec3000303StaysOther()
    {
        var root=Path.Combine(Path.GetTempPath(),"nonretry-ec-3000303-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        var verifier=new TransientEcVerifier(-3000303,"Error Description not available");using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new Registrar(),verifier);
        var ready=lab.StartLocal("self",source,true);
        var running=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1,ProxyRetryCount=3,ValidateRowFormat=false});
        var done=await Wait(lab,running.Id);var row=lab.Page("self",done.Id,"all",1,100).Rows.Single();
        Check(verifier.Calls==1,"EC:-3000303 must not consume the ordinary or deferred retry budget: "+verifier.Calls);
        Check(row.Status=="Other"&&row.BusinessCode=="EC:-3000303","EC:-3000303 must return to Other classification");
        Check(row.TimeoutCount==0&&done.BusinessTimeouts==0,"EC:-3000303 must not increment timeout counters");
        Check(done.DeferredTimeoutsQueued==0&&done.DeferredRetriesCompleted==0,"EC:-3000303 must not enter the end queue");
        Check(row.AppleRawReason=="Error Description not available","EC:-3000303 must retain Apple's raw reason");
    }

    private static async Task FinalTimeout()
    {
        var root=Path.Combine(Path.GetTempPath(),"timeout-final-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        await using var first=new SocksFixture();await using var replacement=new SocksFixture();
        using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new Registrar(),new Verifier(false,true));
        var ready=lab.StartLocal("self",source,true);
        var running=lab.StartSimulation("self",ready.Id,new(){UseProxyFlow=true,UseDevicePool=true,PublicHeadersThroughProxy=true,DeviceCooldownSeconds=0,Concurrency=1,DelayMs=1,ProxyRetryCount=0,ProxyTimeoutSeconds=10,DebugMode=true,ValidateRowFormat=false,DeferredTimeoutLimit=0},[new(){Address=first.Address},new(){Address=replacement.Address}]);
        var done=await Wait(lab,running.Id);var row=lab.Page("self",done.Id,"all",1,100).Rows.Single();
        Check(done.State=="Completed"&&done.Counts["Timeout"]==1&&row.TimeoutCount==1&&row.BusinessCode=="NET_TIMEOUT","final timeout is a row result, not InvalidOperationException");
        Check(done.BusinessTimeouts==1&&done.ProxyEntryFailures==0&&done.ProxyPoolCooling==1&&done.ProxyPoolEvicted==0,"one soft failure must lower quality/cool the IP without immediate eviction");
    }

    private static async Task DeferredTimeoutResolves()
    {
        var root=Path.Combine(Path.GetTempPath(),"deferred-timeout-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        var registrar=new Registrar();var verifier=new DeferredResolveVerifier();var data=Path.Combine(root,"data");
        using var lab=OfflineWorkspace.Create(data,registrar,verifier);var ready=lab.StartLocal("self",source,true);
        var running=lab.StartSimulation("self",ready.Id,new(){UseDevicePool=true,PublicHeaderReuse=7,DeviceCooldownSeconds=0,Concurrency=1,DelayMs=1,ProxyRetryCount=3,ValidateRowFormat=false});
        var done=await Wait(lab,running.Id);var row=lab.Page("self",done.Id,"all",1,100).Rows.Single();
        Check(done.State=="Completed"&&row.Status=="PasswordCorrect"&&verifier.Calls==5,"end queue must replace the first-stage Timeout with the resolved outcome");
        Check(lab.Page("self",done.Id,"Timeout",1,100).Rows.Count==0&&lab.Page("self",done.Id,"PasswordCorrect",1,100).Rows.Single().LineNumber==1,"category indexes must move the row from Timeout to PasswordCorrect");
        Check(row.TimeoutCount==3&&done.DeferredTimeoutsQueued==1&&done.DeferredRetriesCompleted==1&&done.DeferredRetriesResolved==1,"resolved end-queue counters and original timeout count are retained");
        Check(verifier.Devices.Distinct(StringComparer.Ordinal).Count()==2&&registrar.Registered==2&&registrar.Deleted==1,"end queue must discard only its new one-use device, not the healthy primary device");
        Check(registrar.HeaderReuse.ToArray() is [7,1],"end queue public header must be first-use only: "+string.Join(',',registrar.HeaderReuse));
        var folder=Path.Combine(data,done.ResultDirectory);using var db=new SqliteConnection("Data Source="+Path.Combine(folder,"results.sqlite")+";Pooling=False");db.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT state||':'||final_result FROM deferred_retries WHERE line=1";
        Check((string?)cmd.ExecuteScalar()=="Completed:PasswordCorrect","SQLite end-queue ledger must be completed and parseable");
    }

    private static async Task<DataFileView> Wait(DataFileWorkspace lab,string id)
    {
        var end=DateTime.UtcNow.AddSeconds(12);while(true){var view=lab.Get("self",id);if(view.State!="Running")return view;Check(DateTime.UtcNow<end,"timeout recovery fixture deadline");await Task.Delay(10);}
    }
    private static void Check(bool condition,string message){if(!condition)throw new InvalidOperationException(message);}

    private sealed class BoundState(string proxy):IProxyBoundDevice
    {
        public string ProxyAddress{get;set;}=proxy;public bool PublicHeadersThroughProxy=>true;public int ReuseLimit=>15;
    }
    private sealed class Registrar:IDeviceRegistrar
    {
        public int Registered,Deleted,Rebound;public ConcurrentQueue<int> HeaderReuse{get;}=[];
        public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)
        {
            HeaderReuse.Enqueue(request.PublicHeaderReuse);var number=Interlocked.Increment(ref Registered);return Task.FromResult(new RegisteredDevice("device-"+number,DateTimeOffset.UtcNow,new BoundState(request.ProxyAddress),"fixture-model","fixture-os"));
        }
        public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
        public Task DeleteAsync(RegisteredDevice device,CancellationToken token){Interlocked.Increment(ref Deleted);return Task.CompletedTask;}
        public Task RebindProxyAsync(RegisteredDevice device,string proxyAddress,CancellationToken token)
        {
            ((BoundState)device.State!).ProxyAddress=proxyAddress;Interlocked.Increment(ref Rebound);return Task.CompletedTask;
        }
    }
    private sealed class Verifier(bool replaceDevice,bool alwaysTimeout=false):IAccountVerifier
    {
        private int calls;public ConcurrentQueue<string> Proxies{get;}=[];public ConcurrentQueue<string> Devices{get;}=[];
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            Proxies.Enqueue(request.ProxyAddress);Devices.Enqueue(request.Device?.Id??"");
            if(Interlocked.Increment(ref calls)==1||alwaysTimeout)return Task.FromResult(new AccountVerificationResult(AccountOutcome.Timeout,false,new(null,replaceDevice?"NET_SERVER":"NET_TIMEOUT","未执行","fixture timeout"){IsTimeout=true},Retryable:true,Recovery:replaceDevice?RecoveryAction.ReplaceIpAndDevice:RecoveryAction.ReplaceIp));
            return Task.FromResult(new AccountVerificationResult(AccountOutcome.PasswordCorrect,false,new(200,"OK","未执行","fixture success")));
        }
    }
    private sealed class TryAgainVerifier:IAccountVerifier
    {
        public int Calls;
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            var evidence=new VerificationEvidence(200,"APPLE_TRY_AGAIN","未执行","This action could not be completed. Try again.");
            return Task.FromResult(new AccountVerificationResult(AccountOutcome.Timeout,Evidence:evidence,Retryable:true));
        }
    }
    private sealed class DeferredResolveVerifier:IAccountVerifier
    {
        public int Calls;public ConcurrentQueue<string> Devices{get;}=[];
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            Devices.Enqueue(request.Device?.Id??"");var call=Interlocked.Increment(ref Calls);
            return Task.FromResult(call<=4
                ?new AccountVerificationResult(AccountOutcome.Timeout,Evidence:new(200,"APPLE_TRY_AGAIN","未执行","fixture timeout"),Retryable:true)
                :new AccountVerificationResult(AccountOutcome.PasswordCorrect,Evidence:new(200,"OK","未执行","fixture resolved")));
        }
    }
    private sealed class TransientEcVerifier(long ec,string rawReason="Error Description not available"):IAccountVerifier
    {
        public int Calls;
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            Interlocked.Increment(ref Calls);var verdict=AppleVerdict.Classify(ec,rawReason);
            var evidence=new VerificationEvidence(200,verdict.Code,"未执行",verdict.Detail)
            {Ec=ec,Stage=0,SoftwareError=new(){Category="Protocol",ErrorType=verdict.Code,Reason=verdict.Detail,RawError=rawReason}};
            return Task.FromResult(new AccountVerificationResult(verdict.Outcome,Evidence:evidence,Retryable:AppleVerdict.IsRetryCode(verdict.Code)));
        }
    }
    private sealed class HeaderFailureVerifier:IAccountVerifier
    {
        private int calls;public ConcurrentQueue<string> Proxies{get;}=[];public ConcurrentQueue<string> Devices{get;}=[];
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            Proxies.Enqueue(request.ProxyAddress);Devices.Enqueue(request.Device?.Id??"");
            if(Interlocked.Increment(ref calls)<=3)throw new RequestStageTimeoutException("公共头/get_headers",TimeSpan.FromSeconds(10),new OperationCanceledException("fixture"));
            return Task.FromResult(new AccountVerificationResult(AccountOutcome.PasswordCorrect,Evidence:new(200,"OK","未执行","fixture success")));
        }
    }
    private sealed class SocksFixture:IAsyncDisposable
    {
        private readonly TcpListener listener=new(IPAddress.Loopback,0);private readonly CancellationTokenSource stop=new();private readonly Task accept;
        public string Address{get;}
        public SocksFixture(){listener.Start();Address="127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;accept=Task.Run(Accept);}
        private async Task Accept()
        {
            try{while(!stop.IsCancellationRequested){var client=await listener.AcceptTcpClientAsync(stop.Token);_=Task.Run(async()=>{using(client){var stream=client.GetStream();var hello=new byte[3];await stream.ReadExactlyAsync(hello,stop.Token);await stream.WriteAsync(new byte[]{5,0},stop.Token);}},stop.Token);}}
            catch(OperationCanceledException){}catch(ObjectDisposedException){}
        }
        public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();try{await accept;}catch{}stop.Dispose();}
    }
}
