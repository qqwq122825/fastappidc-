using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using Node.Engine.Apple;
using Node.Engine.Verification;

internal static class DeviceInventoryTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Independent registration limit queues missing devices and refreshes routes only after a permit",RegistrationLimit);
        yield return ("Public header limit is independent, and queue waiting does not burn request timeouts",HeaderLimit);
        yield return ("Startup counts provisioned cache without network or account work",Startup);
        yield return ("Cached10/concurrency20 only provisions10; cached workers progress independently",CacheDeficit);
        yield return ("Reordered worker reuse cannot collide with another live physical device",SlotCollision);
        yield return ("Different owner pools cannot lease the same physical identity",OwnerIsolation);
        yield return ("Stopping during fresh registration releases permits without inventing ready devices",CancelRegistration);
        yield return ("Header failure preserves a healthy provisioned device for reuse",HeaderFailure);
        yield return ("Each real provisioning request gets its own timeout budget",RequestBudgets);
    }
    static void Check(bool ok,string text){if(!ok)throw new InvalidOperationException(text);}
    static int Count(AppleDeviceRegistrar registrar,string property)
    {
        var method=registrar.GetType().GetMethod("Inventory")??throw new Exception("startup inventory API is missing");var value=method.Invoke(registrar,null)!;
        return (int)value.GetType().GetProperty(property)!.GetValue(value)!;
    }
    static async Task Startup()
    {
        await using var f=new Fixture(10);Check(Count(f.Registrar,"Provisioned")==10,"startup cached10");Check(f.HeaderCalls==0&&f.LookupCalls==0,"startup must not access network");
    }
    static async Task CacheDeficit()
    {
        await using var f=new Fixture(10){BlockLookups=true};var pool=new DevicePool(f.Registrar,TimeSpan.Zero);pool.Configure(20);
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15));var tasks=Enumerable.Range(0,20).Select(i=>pool.RentAsync(new("self","cache-deficit",i,new RequestStageRunner(TimeSpan.FromSeconds(10))),15,stop.Token)).ToArray();
        try
        {
            await f.WaitLookups(10);Check(tasks.Take(10).All(t=>t.IsCompletedSuccessfully),"cached10 blocked behind fresh registrations");
            Check(f.HeaderCalls==10&&Count(f.Registrar,"Registering")==10&&Count(f.Registrar,"Provisioned")==10,"cached headers must not be counted as new registrations");
            f.LookupGate.TrySetResult();var leases=await Task.WhenAll(tasks);Check(leases.Select(l=>l.Device.Id).Distinct().Count()==20,"exclusive identities");
            Check(f.LookupCalls==10&&f.HeaderCalls==20&&Count(f.Registrar,"Provisioned")==20,"exactly10 actual provisioning workflows");
            var retained=leases[0].Device.Id;leases[0].BeginUse();leases[0].CompleteUse();foreach(var lease in leases)await lease.DisposeAsync();
            Check(pool.Snapshot() is {Idle:20,Leased:0,Registering:0},"stop/return must retain20 healthy devices");
            await using var reused=await pool.RentAsync(new("self","next-task",0),15,default);Check(reused.Device.Id==retained&&reused.Used==1,"stop must preserve use count");
            var restart=new AppleDeviceRegistrar(new AppleAnisetteClient(f.Settings,f.Store,new HttpClient(f.Handler),new HttpClient(f.Handler)));
            Check(Count(restart,"Provisioned")==20,"EXE restart must count cached20 without provisioning again");
        }
        finally{f.LookupGate.TrySetResult();stop.Cancel();try{await Task.WhenAll(tasks);}catch{}foreach(var task in tasks)if(task.IsCompletedSuccessfully)await task.Result.DisposeAsync();}
    }
    static async Task SlotCollision()
    {
        await using var f=new Fixture(2);var pool=new DevicePool(f.Registrar,TimeSpan.Zero);pool.Configure(2);
        var old0=await pool.RentAsync(new("self","first",0),15,default);var old1=await pool.RentAsync(new("self","first",1),15,default);
        await old1.DisposeAsync();await old0.DisposeAsync();var a=await pool.RentAsync(new("self","second",0),15,default);var b=await pool.RentAsync(new("self","second",1),15,default);
        a.Invalidate();await a.DisposeAsync();await using var replacement=await pool.RentAsync(new("self","second",0),15,default);
        Check(replacement.Device.Id!=b.Device.Id,"worker-index collision returned an in-use identity");var context=(AppleDeviceContext)b.Device.State!;
        Check(File.Exists(Path.Combine(f.Store.Root,context.Slot,"anisette-v3.json")),"cleanup erased another live device");await b.DisposeAsync();
    }
    static async Task OwnerIsolation()
    {
        await using var f=new Fixture(2);var a=new DevicePool(f.Registrar,TimeSpan.Zero);var b=new DevicePool(f.Registrar,TimeSpan.Zero);
        await using var first=await a.RentAsync(new("a","first",0),15,default);await using var second=await b.RentAsync(new("b","second",0),15,default);
        Check(first.Device.Id!=second.Device.Id,"different owner pools shared a physical device");
    }
    static async Task CancelRegistration()
    {
        await using var f=new Fixture(0){BlockLookups=true};var pool=new DevicePool(f.Registrar,TimeSpan.Zero);using var stop=new CancellationTokenSource();
        var task=pool.RentAsync(new("self","cancel",0,new RequestStageRunner(TimeSpan.FromSeconds(10))),15,stop.Token);
        await f.WaitLookups(1);stop.Cancel();try{await task;throw new Exception("cancellation ignored");}catch(OperationCanceledException){}
        Check(pool.Snapshot() is {Leased:0,Registering:0},"cancellation leaked permits");Check(Count(f.Registrar,"Provisioned")==0&&Count(f.Registrar,"Registering")==0,"incomplete identity counted ready");
    }
    static async Task HeaderFailure()
    {
        await using var f=new Fixture(1){FailHeaders=true};var pool=new DevicePool(f.Registrar,TimeSpan.Zero);
        try{await pool.RentAsync(new("self","header-failure",0),15,default);throw new Exception("expected header failure");}catch(InvalidOperationException){}
        Check(Count(f.Registrar,"Provisioned")==1,"header transport failure deleted a healthy identity");f.FailHeaders=false;
        await using var recovered=await pool.RentAsync(new("self","retry",0),15,default);Check(f.LookupCalls==0,"cached device was provisioned again");
    }
    static async Task RequestBudgets()
    {
        await using var f=new Fixture(0){RequestDelayMs=240};var pool=new DevicePool(f.Registrar,TimeSpan.Zero);var clock=Stopwatch.StartNew();
        await using var device=await pool.RentAsync(new("self","budgets",0,new RequestStageRunner(TimeSpan.FromMilliseconds(600))),15,default);
        Check(clock.ElapsedMilliseconds>=900&&f.LookupCalls==1&&f.HeaderCalls==1,"multi-request provisioning was truncated by one shared budget");
    }
    static void Configure(Fixture fixture,int registrations,int headers)
    {
        var method=fixture.Registrar.GetType().GetMethod("ConfigurePreparation")??throw new Exception("independent preparation limits missing");
        method.Invoke(fixture.Registrar,[registrations,headers]);
    }
    static async Task RegistrationLimit()
    {
        await using var f=new Fixture(0){BlockLookups=true};Configure(f,2,3);using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));var freshCalls=0;
        var tasks=Enumerable.Range(0,6).Select(i=>
        {
            var request=new DeviceRegistrationRequest("self","registration-limit",i,i<2?null:new RequestStageRunner(TimeSpan.FromMilliseconds(600)));
            var fresh=request.GetType().GetProperty("FreshProxy")??throw new Exception("late fresh route supplier missing");
            fresh.SetValue(request,new Func<CancellationToken,Task<string>>(ct=>{Interlocked.Increment(ref freshCalls);return Task.FromResult("192.0.2.10:1080");}));
            return f.Registrar.RegisterAsync(request,stop.Token);
        }).ToArray();
        try
        {
            await f.WaitLookups(2);await Task.Delay(700,stop.Token);
            Check(f.LookupCalls==2&&freshCalls==2&&Count(f.Registrar,"Registering")==2&&Count(f.Registrar,"WaitingRegistration")==4,"registration gate/late route acquisition");
            f.LookupGate.TrySetResult();var devices=await Task.WhenAll(tasks);Check(devices.Length==6&&freshCalls==6,"queue wait wrongly consumed per-request budget");
            foreach(var device in devices)await f.Registrar.RetireAsync(device,default);
        }
        finally{stop.Cancel();f.LookupGate.TrySetResult();try{await Task.WhenAll(tasks);}catch{}}
    }
    static async Task HeaderLimit()
    {
        await using var f=new Fixture(6){BlockHeaders=true};Configure(f,2,3);using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var tasks=Enumerable.Range(0,6).Select(i=>f.Registrar.RegisterAsync(new("self","header-limit",i,i<3?null:new RequestStageRunner(TimeSpan.FromMilliseconds(600))),stop.Token)).ToArray();
        try
        {
            var until=DateTime.UtcNow.AddSeconds(5);while(f.HeaderCalls<3){Check(DateTime.UtcNow<until,"header barrier");await Task.Delay(5);}
            await Task.Delay(700,stop.Token);Check(f.HeaderCalls==3&&Count(f.Registrar,"PreparingHeaders")==3&&Count(f.Registrar,"WaitingHeaders")==3&&Count(f.Registrar,"Registering")==0,"headers were counted as registration or not limited");
            f.HeaderGate.TrySetResult();var devices=await Task.WhenAll(tasks);Check(devices.Length==6&&f.LookupCalls==0,"queued cached devices were needlessly registered/timed out");
            foreach(var device in devices)await f.Registrar.RetireAsync(device,default);
        }
        finally{stop.Cancel();f.HeaderGate.TrySetResult();try{await Task.WhenAll(tasks);}catch{}}
    }
    sealed class Fixture:IAsyncDisposable
    {
        readonly HttpListener listener=new();readonly CancellationTokenSource stop=new();readonly Task loop;readonly List<Task> clients=[];
        public readonly AppleDeviceStateStore Store;public readonly AppleVerificationSettings Settings;public readonly AppleDeviceRegistrar Registrar;public readonly FixtureHandler Handler;
        public int LookupCalls,HeaderCalls,RequestDelayMs;public bool BlockLookups,FailHeaders,BlockHeaders;public readonly TaskCompletionSource HeaderGate=new(TaskCreationOptions.RunContinuationsAsynchronously);public readonly TaskCompletionSource LookupGate=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Fixture(int cached)
        {
            var root=Path.Combine(Path.GetTempPath(),"node-inventory-test-"+Guid.NewGuid().ToString("N"));Store=new(root);
            for(var i=0;i<cached;i++){var slot=AppleDeviceStateStore.SlotName(i);var identity=Store.LoadOrCreate(slot);identity.AdiPb="AQID";Store.Save(slot,identity);}
            var port=new TcpListener(IPAddress.Loopback,0);port.Start();var number=((IPEndPoint)port.LocalEndpoint).Port;port.Stop();
            var origin="http://127.0.0.1:"+number;listener.Prefixes.Add(origin+"/");listener.Start();loop=Accept();
            Settings=new(){DeviceDirectory=root,AnisetteOrigins=[origin],ExtraCaPem=null};Handler=new(this);
            Registrar=new(new AppleAnisetteClient(Settings,Store,new HttpClient(Handler),new HttpClient(Handler)));
        }
        public async Task WaitLookups(int count){var until=DateTime.UtcNow.AddSeconds(12);while(Volatile.Read(ref LookupCalls)<count){Check(DateTime.UtcNow<until,"lookup barrier deadline");await Task.Delay(5);}}
        async Task Accept()
        {
            try{while(!stop.IsCancellationRequested){var context=await listener.GetContextAsync().WaitAsync(stop.Token);lock(clients)clients.Add(Session(context));}}
            catch(OperationCanceledException){}catch(HttpListenerException)when(stop.IsCancellationRequested){}catch(ObjectDisposedException)when(stop.IsCancellationRequested){}
        }
        async Task Session(HttpListenerContext context)
        {
            try
            {
                using var socket=(await context.AcceptWebSocketAsync(null)).WebSocket;var buffer=new byte[4096];
                async Task Send(object value)=>await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value),WebSocketMessageType.Text,true,stop.Token);
                async Task Receive(){var result=await socket.ReceiveAsync(buffer,stop.Token);Check(result.MessageType==WebSocketMessageType.Text,"fixture reply");}
                await Send(new{result="GiveIdentifier"});await Receive();await Send(new{result="GiveStartProvisioningData"});await Receive();
                await Send(new{result="GiveEndProvisioningData",cpim="AQID"});await Receive();await Send(new{result="ProvisioningSuccess",adi_pb="AQID"});
                // Wait for the client to dispose its session before the fixture terminates.
                try{await socket.ReceiveAsync(buffer,stop.Token);}catch(WebSocketException){}
            }
            catch(Exception error)when(stop.IsCancellationRequested&&error is OperationCanceledException or WebSocketException or ObjectDisposedException){}
            catch(WebSocketException){} // Client may abort an intentionally timed-out fixture.
        }
        public async ValueTask DisposeAsync(){stop.Cancel();LookupGate.TrySetResult();HeaderGate.TrySetResult();listener.Stop();await loop;Task[] all;lock(clients)all=clients.ToArray();try{await Task.WhenAll(all);}catch(OperationCanceledException){}listener.Close();stop.Dispose();}
        public sealed class FixtureHandler(Fixture owner):HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
            {
                var path=request.RequestUri!.AbsolutePath;
                if(path.EndsWith("/lookup")){Interlocked.Increment(ref owner.LookupCalls);if(owner.BlockLookups)await owner.LookupGate.Task.WaitAsync(token);}
                if(owner.RequestDelayMs>0)await Task.Delay(owner.RequestDelayMs,token);
                if(path=="/v3/get_headers")
                {
                    Interlocked.Increment(ref owner.HeaderCalls);if(owner.BlockHeaders)await owner.HeaderGate.Task.WaitAsync(token);if(owner.FailHeaders)throw new HttpRequestException("fixture header transport failure");
                    return new(HttpStatusCode.OK){Content=new StringContent("{\"result\":\"Headers\",\"X-Apple-I-MD\":\"fixture\",\"X-Apple-I-MD-M\":\"fixture\",\"X-Apple-I-MD-RINFO\":\"17106176\"}")};
                }
                PlDict result;
                if(path.EndsWith("/lookup"))result=new PlDict().Add("urls",new PlDict().Add("midStartProvisioning",new PlString("https://fixture.apple.com/start")).Add("midFinishProvisioning",new PlString("https://fixture.apple.com/finish")));
                else result=new PlDict().Add("Response",new PlDict().Add("spim",new PlString("AQID")).Add("ptm",new PlString("AQID")).Add("tk",new PlString("AQID")));
                return new(HttpStatusCode.OK){Content=new ByteArrayContent(Plist.WriteXml(result))};
            }
        }
    }
}
