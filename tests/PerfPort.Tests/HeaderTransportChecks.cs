using System.Reflection;
using Node.Engine.Apple;

/// <summary>One worker session owns exactly one public-header transport per proxy route.
/// It is never the GSA client (different trust policy), it survives every refresh, and it
/// is rebuilt only when the route actually changes.</summary>
internal static class HeaderTransportChecks
{
    private static readonly BindingFlags Flags=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
    private static object NewSession(AppleAnisetteClient anisette,AppleVerificationSettings settings)
        =>new AppleGsaVerifier(settings,anisette).CreateSession();
    private static HttpClient HeaderClient(object session,string? address)
        =>(HttpClient)session.GetType().GetMethod("HeaderClient",Flags)!.Invoke(session,new object?[]{address})!;
    private static HttpClient BusinessClient(object session,string? address)
    {
        var route=string.IsNullOrWhiteSpace(address)?null:AppleProxyRoute.Parse(address);
        return (HttpClient)session.GetType().GetMethod("Client",Flags)!.Invoke(session,new object?[]{route,address??""})!;
    }
    private static bool IsDisposed(HttpClient client)
    {
        for(var type=client.GetType();type is not null;type=type.BaseType)
        {
            var field=type.GetField("_disposed",BindingFlags.Instance|BindingFlags.NonPublic);
            if(field?.GetValue(client) is bool value)return value;
        }
        return false;
    }

    internal static void RunSessionClient()
    {
        var directory=Path.Combine(Path.GetTempPath(),"header-transport-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        try
        {
            var settings=new AppleVerificationSettings{AnisetteOrigins=["https://ani.invalid"],DeviceDirectory=directory,ExtraCaPem=null};
            var anisette=new AppleAnisetteClient(settings);
            var session=NewSession(anisette,settings);

            const string Address="socks5://198.51.100.61:1080";
            var first=HeaderClient(session,Address);
            var again=HeaderClient(session,Address);
            if(!ReferenceEquals(first,again))throw new Exception("Same route rebuilt the public-header client instead of reusing it");

            var business=BusinessClient(session,Address);
            if(ReferenceEquals(business,first))throw new Exception("Public headers shared the GSA business client; the extra CA policy would leak");

            var other=HeaderClient(session,"socks5://198.51.100.62:1080");
            if(ReferenceEquals(other,first))throw new Exception("A different proxy route kept the previous public-header client");
            if(!IsDisposed(first))throw new Exception("Rebuilt route did not dispose the previous public-header client");

            var direct=HeaderClient(session,null);
            if(ReferenceEquals(direct,other))throw new Exception("Direct public headers reused a proxied client");

            // Registration and route rotation ask the session for these; they must be the same
            // two long-lived objects, never fresh ones per call.
            var viaInterface=(Node.Engine.Verification.IAccountVerifierTransport)session;
            var anisetteNow=viaInterface.Anisette(Address);
            if(!ReferenceEquals(anisetteNow,HeaderClient(session,Address)))throw new Exception("Anisette(address) built a new client instead of returning the session's");
            if(!ReferenceEquals(anisetteNow,viaInterface.Anisette(Address)))throw new Exception("Anisette(address) is not stable across calls");
            var appleNow=viaInterface.Apple(Address);
            if(!ReferenceEquals(appleNow,BusinessClient(session,Address)))throw new Exception("Apple(address) built a new client instead of returning the session's");
            if(!ReferenceEquals(appleNow,viaInterface.Apple(Address)))throw new Exception("Apple(address) is not stable across calls");
            if(ReferenceEquals(appleNow,anisetteNow))throw new Exception("Apple(address) and Anisette(address) collapsed into one client; the TLS policies differ");

            ((IAsyncDisposable)session).DisposeAsync().AsTask().GetAwaiter().GetResult();
            if(!IsDisposed(other)||!IsDisposed(direct))throw new Exception("Session disposal left a public-header client alive");
            if(!IsDisposed(business))throw new Exception("Session disposal left the business client alive");
            Console.WriteLine("{\"session_scope\":\"per_worker\",\"rebuild_on_route_change\":true,\"separate_from_gsa_client\":true,\"disposed_with_session\":true}");
        }
        finally{Directory.Delete(directory,true);}
    }

    internal static async Task RunTransportReuseAsync()
    {
        var folder=Path.Combine(Path.GetTempPath(),"header-transport-replay-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        await using var server=await HeaderFixtureServer.StartAsync().ConfigureAwait(false);
        try
        {
            var settings=new AppleVerificationSettings{AnisetteOrigins=[server.Origin],DeviceDirectory=folder,ExtraCaPem=null};
            var store=new AppleDeviceStateStore(folder);
            var identity=store.LoadOrCreate("slot-0");identity.AdiPb="AQID";store.Save("slot-0",identity);
            var anisette=new AppleAnisetteClient(settings,store);
            var transport=new HttpClient(new SocketsHttpHandler{UseProxy=false,PooledConnectionLifetime=TimeSpan.FromMinutes(5)}){Timeout=Timeout.InfiniteTimeSpan};
            try
            {
                var first=await anisette.GetHeadersAsync("slot-0",identity,null,CancellationToken.None,transport:transport).ConfigureAwait(false);
                if(first.Md!="am-1")throw new Exception("Transport refresh lost the server value: "+first.Md);
                // Reuses the same client; the fixture kills the pooled connection mid-request.
                var second=await anisette.GetHeadersAsync("slot-0",identity,null,CancellationToken.None,transport:transport).ConfigureAwait(false);
                if(second.Md!="am-3")throw new Exception("Replay did not complete on the owner's client: "+second.Md);
                if(IsDisposed(transport))throw new Exception("The engine disposed a transport it does not own");
                if(server.Connections!=2)throw new Exception("Expected a dead keep-alive plus a fresh connection, saw "+server.Connections);
                if(server.Requests!=3)throw new Exception("Expected three requests (ok, killed, replay), saw "+server.Requests);
                Console.WriteLine($"{{\"transport_owner\":\"session\",\"refreshes\":2,\"connections\":{server.Connections},\"note\":\"second connection only because the fixture kills the keep-alive\",\"transport_disposed\":false}}");
            }
            finally{transport.Dispose();}
        }
        finally{Directory.Delete(folder,true);}
    }
}
