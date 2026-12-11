using Node.Contracts;
using Node.Engine;
using Node.Engine.Apple;
using Node.Engine.Verification;
/// <summary>Registration must use the transports the worker already owns: the identity is
/// pre-provisioned here so only the header fetch runs, and the fixture proves the request
/// travelled on the supplied client instead of a throw-away one.</summary>
internal static class HeaderRegistrationTransportChecks
{
    private sealed class CountingTransport(HttpClient anisette,HttpClient apple):IAccountVerifierTransport
    {
        public int AnisetteCalls,AppleCalls;
        public HttpClient Anisette(string proxyAddress){AnisetteCalls++;return anisette;}
        public HttpClient Apple(string proxyAddress){AppleCalls++;return apple;}
    }
    private static bool IsDisposed(HttpClient client)
    {
        for(var type=client.GetType();type is not null;type=type.BaseType)
        {
            var field=type.GetField("_disposed",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic);
            if(field?.GetValue(client) is bool value)return value;
        }
        return false;
    }

    internal static async Task Run()
    {
        var folder=Path.Combine(Path.GetTempPath(),"registration-transport-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        await using var server=await HeaderFixtureServer.StartAsync().ConfigureAwait(false);
        try
        {
            var settings=new AppleVerificationSettings{AnisetteOrigins=[server.Origin],DeviceDirectory=folder,ExtraCaPem=null};
            var store=new AppleDeviceStateStore(folder);
            // Pre-provisioned identity: registration skips lookup/WebSocket provisioning, so the
            // only HTTP left is the public-header fetch.
            var identity=store.LoadOrCreate(AppleDeviceStateStore.SlotName(0));
            identity.AdiPb="AQID";store.Save(AppleDeviceStateStore.SlotName(0),identity);

            var anisette=new AppleAnisetteClient(settings,store);
            var registrar=new AppleDeviceRegistrar(anisette);
            var headerClient=new HttpClient(new SocketsHttpHandler{UseProxy=false,PooledConnectionLifetime=TimeSpan.FromMinutes(5)}){Timeout=Timeout.InfiniteTimeSpan};
            var appleClient=new HttpClient(new SocketsHttpHandler{UseProxy=false}){Timeout=Timeout.InfiniteTimeSpan};
            var transport=new CountingTransport(headerClient,appleClient);
            try
            {
                var request=new DeviceRegistrationRequest("self","task",0,new RequestStageRunner(TimeSpan.FromSeconds(10)),
                    ProxyAddress:"socks5://198.51.100.71:1080",PublicHeadersThroughProxy:true,PublicHeaderReuse:5,Transport:transport);
                var device=await registrar.RegisterAsync(request,CancellationToken.None).ConfigureAwait(false);
                if(transport.AnisetteCalls!=1)throw new Exception("Registration did not ask the worker for its header client: "+transport.AnisetteCalls);
                if(transport.AppleCalls!=0)throw new Exception("Pre-provisioned identity still requested an Apple client: "+transport.AppleCalls);
                if(server.Requests!=1)throw new Exception("Header request did not use the supplied client (fixture saw "+server.Requests+" requests)");
                if(IsDisposed(headerClient))throw new Exception("Registration disposed a client it does not own");

                // Route rotation refreshes headers too; it must keep using the same object.
                await registrar.RebindProxyAsync(device,"socks5://198.51.100.72:1080",new RequestStageRunner(TimeSpan.FromSeconds(10)),CancellationToken.None,transport).ConfigureAwait(false);
                if(transport.AnisetteCalls!=2)throw new Exception("Rotation did not reuse the worker transport: "+transport.AnisetteCalls);
                // The fixture kills the second request on the first connection; the same client
                // replays it, so three requests on the fixture and still two factory calls.
                if(server.Requests!=3)throw new Exception("Rotation header request bypassed the supplied client: "+server.Requests);
                if(IsDisposed(headerClient))throw new Exception("Rotation disposed a client it does not own");
                Console.WriteLine($"{{\"registration_used_worker_client\":true,\"rotation_used_worker_client\":true,\"anisette_factory_calls\":{transport.AnisetteCalls},\"apple_factory_calls\":{transport.AppleCalls},\"fixture_requests\":{server.Requests}}}");
                await registrar.RetireAsync(device,CancellationToken.None).ConfigureAwait(false);
            }
            finally{headerClient.Dispose();appleClient.Dispose();}
        }
        finally{Directory.Delete(folder,true);}
    }
}
