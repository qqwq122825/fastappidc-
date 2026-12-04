using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;

internal static class TimeoutRecoveryTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Ordinary timeout evicts IP, gets a new route and rebinds public headers",()=>Run(false));
        yield return ("Device timeout evicts IP, deletes the old device and registers a replacement",()=>Run(true));
        yield return ("Final timeout in debug mode never reads a disposed proxy lease",FinalTimeout);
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
        Check(done.State=="Completed"&&done.Counts["PasswordCorrect"]==1,"retry must complete through replacement route");
        Check(lab.Page("self",done.Id,"all",1,100).Rows.Single().TimeoutCount==1,"successful retry retains one observed timeout");
        Check(verifier.Proxies.Count==2&&verifier.Proxies.Distinct(StringComparer.OrdinalIgnoreCase).Count()==2,"retry must not reuse the timed-out IP");
        Check(done.ProxyHandshakeAttempts==2&&done.ProxyHandshakeSucceeded==2,"both old and replacement routes require SOCKS5 handshake");
        if(replaceDevice)
        {
            Check(registrar.Registered==2&&registrar.Deleted==1&&registrar.Rebound==0,"device timeout must delete then register, not merely rebind");
            Check(verifier.Devices.Distinct(StringComparer.Ordinal).Count()==2,"retry must use a new device");
        }
        else
        {
            Check(registrar.Registered==1&&registrar.Deleted==0&&registrar.Rebound==1,"ordinary timeout must preserve device and rebind headers once");
            Check(verifier.Devices.Distinct(StringComparer.Ordinal).Count()==1,"ordinary timeout must retain device identity");
        }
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
