using Node.Engine.Apple;
/// <summary>Regression for the pooled-connection replay: a proxy or edge may close a
/// keep-alive connection after the request was written but before any response. The
/// request was never answered, so get_headers replays once on a fresh connection of the
/// same client instead of failing the whole refresh.</summary>
internal static class HeaderRetryChecks
{
    internal static async Task Run()
    {
        // A dead endpoint must not eat the whole stage budget: every endpoint gets its own slice.
        // A dead endpoint must be cut loose on its own slice: the whole call must finish far
        // below two full stage budgets even though the first endpoint never answers.
        await using(var blackHole=new BlackHoleServer())
        {
            var sliceFolder=Path.Combine(Path.GetTempPath(),"per-origin-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(sliceFolder);
            await using var live=await HeaderFixtureServer.StartAsync().ConfigureAwait(false);
            var settings=new AppleVerificationSettings{AnisetteOrigins=[blackHole.Origin,live.Origin],DeviceDirectory=sliceFolder,ExtraCaPem=null};
            var store=new AppleDeviceStateStore(sliceFolder);
            var identity=store.LoadOrCreate("slot-0");identity.AdiPb="AQID";store.Save("slot-0",identity);
            var client=new Node.Engine.Apple.AppleAnisetteClient(settings);
            var stages=new Node.Engine.Verification.RequestStageRunner(TimeSpan.FromSeconds(30));
            var watch=System.Diagnostics.Stopwatch.StartNew();
            var headers=await client.GetHeadersAsync("slot-0",identity,null,CancellationToken.None,stages);
            watch.Stop();
            if(headers.Md.Length==0)throw new Exception("no headers from the live endpoint");
            if(watch.Elapsed.TotalSeconds>Node.Engine.Apple.AppleAnisetteClient.PerOriginBudgetSeconds+5)
                throw new Exception("per-endpoint slice not applied: "+watch.Elapsed.TotalSeconds.ToString("0.0")+"s");
            Console.WriteLine("{\"per_origin_elapsed_s\":"+watch.Elapsed.TotalSeconds.ToString("0.0")+"}");
        }
        var slice=Node.Engine.Apple.AppleAnisetteClient.PerOriginBudgetSeconds;
        if(slice<4||slice>10)throw new Exception("per-origin budget out of the useful range: "+slice);
        var folder=Path.Combine(Path.GetTempPath(),"header-retry-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        await using var server=await HeaderFixtureServer.StartAsync().ConfigureAwait(false);
        try
        {
            var settings=new AppleVerificationSettings{AnisetteOrigins=[server.Origin],DeviceDirectory=folder,ExtraCaPem=null};
            var store=new AppleDeviceStateStore(folder);
            var identity=store.LoadOrCreate("slot-0");identity.AdiPb="AQID";store.Save("slot-0",identity);
            var anisette=new AppleAnisetteClient(settings,store);

            // No owner and no proxy route: the long-lived direct client is used, which is the
            // registration path for a task without a device pool.
            var first=await anisette.GetHeadersAsync("slot-0",identity,null,CancellationToken.None).ConfigureAwait(false);
            if(first.Md!="am-1")throw new Exception("First refresh lost the server value: "+first.Md);
            var second=await anisette.GetHeadersAsync("slot-0",identity,null,CancellationToken.None).ConfigureAwait(false);
            if(second.Md!="am-3")throw new Exception("Replay after a dead keep-alive did not reach a live connection: "+second.Md);
            if(server.Connections!=2)throw new Exception("Expected two connections (dead keep-alive + replay), saw "+server.Connections);
            if(server.Requests!=3)throw new Exception("Expected three requests (ok, killed, replay), saw "+server.Requests);

            // Cancellation must stay authoritative: no replay may swallow it.
            using var cancel=new CancellationTokenSource();cancel.Cancel();
            var cancelled=false;
            try{await anisette.GetHeadersAsync("slot-0",identity,null,cancel.Token).ConfigureAwait(false);}
            catch(OperationCanceledException){cancelled=true;}
            if(!cancelled)throw new Exception("Cancelled refresh was not reported as cancellation");
            Console.WriteLine($"{{\"connections\":{server.Connections},\"requests\":{server.Requests},\"replayed\":true,\"cancel_preserved\":true}}");
        }
        finally{Directory.Delete(folder,true);}
    }
}
