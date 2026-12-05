using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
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
        yield return ("Public-header failure deletes the IP but refreshes headers on the same device",PublicHeaderFailureKeepsDevice);
        yield return ("Final timeout in debug mode never reads a disposed proxy lease",FinalTimeout);
        yield return ("Configured retry budget is really spent on an Apple business timeout and shown on the row",RetryBudgetSpent);
        yield return ("EC:-332000 spends the current retry budget and preserves Apple's raw reason",Ec332000RetryBudget);
        yield return ("EC:-3000303 spends the current retry budget and preserves Apple's raw reason",Ec3000303RetryBudget);
    }

    private static async Task MultiIpModeKeepsBusinessRetry()
    {
        var root=Path.Combine(Path.GetTempPath(),"timeout-multi-ip-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        await using var first=new SocksFixture();await using var replacement=new SocksFixture();
        var verifier=new Verifier(false);using var lab=new DataFileWorkspace(Path.Combine(root,"data"),new Registrar(),verifier);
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
        var registrar=new Registrar();var verifier=new HeaderFailureVerifier();using var lab=new DataFileWorkspace(Path.Combine(root,"data"),registrar,verifier);
        var ready=lab.StartLocal("self",source,true);
        var running=lab.StartSimulation("self",ready.Id,new(){UseProxyFlow=true,UseDevicePool=true,PublicHeadersThroughProxy=true,DeviceCooldownSeconds=0,Concurrency=1,DelayMs=1,ProxyRetryCount=3,ProxyTimeoutSeconds=10,ValidateRowFormat=false},[new(){Address=first.Address},new(){Address=second.Address}]);
        var done=await Wait(lab,running.Id);
        Check(done.State=="Completed"&&done.Counts["PasswordCorrect"]==1,"header recovery completes");
        Check(done.ProxyPoolEvicted==1&&done.ProxyEntryFailures>=1,"failed public-header IP must be deleted");
        Check(registrar.Registered==1&&registrar.Deleted==0&&registrar.Rebound==1,"public-header failure must refresh the same device instead of deleting it");
        Check(verifier.Devices.Distinct(StringComparer.Ordinal).Count()==1&&verifier.Proxies.Distinct(StringComparer.OrdinalIgnoreCase).Count()==2,"same device retries through a different IP");
    }

    private static async Task Run(bool replaceDevice)
    {
        var root=Path.Combine(Path.GetTempPath(),"timeout-recovery-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        await using var first=new SocksFixture();await using var second=new SocksFixture();
        var registrar=new Registrar();var verifier=new Verifier(replaceDevice);
        using var lab=new DataFileWorkspace(Path.Combine(root,"data"),registrar,verifier);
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
            Check(registrar.Registered==1&&registrar.Deleted==0&&registrar.Rebound==1,"device-marked timeout must preserve and rebind the device until its use limit");
            Check(verifier.Devices.Distinct(StringComparer.Ordinal).Count()==1,"retry must keep the same device identity");
        }
        else
        {
            Check(registrar.Registered==1&&registrar.Deleted==0&&registrar.Rebound==1,"ordinary business timeout must preserve device and rebind headers to the alternative IP");
            Check(verifier.Devices.Distinct(StringComparer.Ordinal).Count()==1,"ordinary timeout must retain device identity");
        }
    }

    private static async Task RetryBudgetSpent()
    {
        var root=Path.Combine(Path.GetTempPath(),"retry-budget-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        var verifier=new TryAgainVerifier();
        using var lab=new DataFileWorkspace(Path.Combine(root,"data"),new Registrar(),verifier);
        var ready=lab.StartLocal("self",source,true);
        var running=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1,ProxyRetryCount=3,ValidateRowFormat=false});
        var done=await Wait(lab,running.Id);var row=lab.Page("self",done.Id,"all",1,100).Rows.Single();
        Check(verifier.Calls==4,"retry budget 3 means one first attempt plus three retries: "+verifier.Calls);
        Check(row.Status=="Timeout"&&row.BusinessCode=="APPLE_TRY_AGAIN"&&row.Reason.Contains("Try again"),"business try-again stays an explicit timeout result");
        Check(row.TimeoutCount==3,"the row must show the three timeouts that were retried: "+row.TimeoutCount);
        Check(done.BusinessTimeouts==4,"all four attempts count as business timeouts: "+done.BusinessTimeouts);
        var budget=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1,ProxyRetryCount=0,ValidateRowFormat=false});
        var none=await Wait(lab,budget.Id);var plain=lab.Page("self",none.Id,"all",1,100).Rows.Single();
        Check(plain.TimeoutCount==0,"retry budget 0 spends no retry and shows none: "+plain.TimeoutCount);
    }

    private static async Task Ec332000RetryBudget()
        =>await TransientEcRetryBudget(-332000,AppleVerdict.TransientRetryCode);

    private static async Task Ec3000303RetryBudget()
        =>await TransientEcRetryBudget(-3000303,AppleVerdict.UnavailableRetryCode);

    private static async Task TransientEcRetryBudget(long ec,string expectedCode)
    {
        var root=Path.Combine(Path.GetTempPath(),"transient-ec-retry-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        var verifier=new TransientEcVerifier(ec);using var lab=new DataFileWorkspace(Path.Combine(root,"data"),new Registrar(),verifier);
        var ready=lab.StartLocal("self",source,true);
        var running=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1,ProxyRetryCount=3,ValidateRowFormat=false});
        var done=await Wait(lab,running.Id);var row=lab.Page("self",done.Id,"all",1,100).Rows.Single();
        Check(verifier.Calls==4,$"EC:{ec} must spend first attempt plus three retries: "+verifier.Calls);
        Check(row.Status=="Timeout"&&row.BusinessCode==expectedCode,$"final EC:{ec} remains an explicit timeout result");
        Check(row.TimeoutCount==3&&done.BusinessTimeouts==4,$"EC:{ec} retry counters are not lost");
        Check(row.AppleRawReason=="Error Description not available",$"Apple's raw EC:{ec} reason must remain visible: "+row.AppleRawReason);
    }

    private static async Task FinalTimeout()
    {
        var root=Path.Combine(Path.GetTempPath(),"timeout-final-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var source=Path.Combine(root,"one.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly");
        await using var first=new SocksFixture();await using var replacement=new SocksFixture();
        using var lab=new DataFileWorkspace(Path.Combine(root,"data"),new Registrar(),new Verifier(false,true));
        var ready=lab.StartLocal("self",source,true);
        var running=lab.StartSimulation("self",ready.Id,new(){UseProxyFlow=true,UseDevicePool=true,PublicHeadersThroughProxy=true,DeviceCooldownSeconds=0,Concurrency=1,DelayMs=1,ProxyRetryCount=0,ProxyTimeoutSeconds=10,DebugMode=true,ValidateRowFormat=false},[new(){Address=first.Address},new(){Address=replacement.Address}]);
        var done=await Wait(lab,running.Id);var row=lab.Page("self",done.Id,"all",1,100).Rows.Single();
        Check(done.State=="Completed"&&done.Counts["Timeout"]==1&&row.TimeoutCount==1&&row.BusinessCode=="NET_TIMEOUT","final timeout is a row result, not InvalidOperationException");
        Check(done.BusinessTimeouts==1&&done.ProxyEntryFailures==0&&done.ProxyPoolCooling==0,"final business timeout does not penalize the IP");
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
        public int Registered,Deleted,Rebound;
        public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)
        {
            var number=Interlocked.Increment(ref Registered);return Task.FromResult(new RegisteredDevice("device-"+number,DateTimeOffset.UtcNow,new BoundState(request.ProxyAddress),"fixture-model","fixture-os"));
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
    private sealed class TransientEcVerifier(long ec):IAccountVerifier
    {
        public int Calls;
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            Interlocked.Increment(ref Calls);var verdict=AppleVerdict.Classify(ec,"Error Description not available");
            var evidence=new VerificationEvidence(200,verdict.Code,"未执行",verdict.Detail)
            {Ec=ec,Stage=0,SoftwareError=new(){Category="Protocol",ErrorType=verdict.Code,Reason=verdict.Detail,RawError="Error Description not available"}};
            return Task.FromResult(new AccountVerificationResult(verdict.Outcome,Evidence:evidence,Retryable:true));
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
