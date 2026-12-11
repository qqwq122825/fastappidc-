using Node.Contracts;
using Node.Engine;
using Node.Engine.Apple;
using Node.Engine.Verification;
/// <summary>Device identities must survive a task: after a normal finish and after a user
/// stop, the slots are handed back to the registrar, so the next task reuses them instead of
/// provisioning brand-new ones (a new slot means another WebSocket registration).</summary>
internal static class DeviceReuseAcrossTasksChecks
{
    private sealed class CountingAccountVerifier(int delayMs):IAccountVerifier
    {
        public int Calls;
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            if(request.Stages is { } stages)await stages.RunAsync("账号验证",ct=>Task.Delay(delayMs,ct),token);
            else await Task.Delay(delayMs,token);
            return new(AccountOutcome.PasswordCorrect,Evidence:new VerificationEvidence(200,"MOCK_OK","未执行","合成结果","",true));
        }
    }

    internal static async Task Run()
    {
        var folder=Path.Combine(Path.GetTempPath(),"device-reuse-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        await using var server=await HeaderFixtureServer.StartAsync().ConfigureAwait(false);
        try
        {
            var dataRoot=Path.Combine(folder,"data");Directory.CreateDirectory(dataRoot);
            var settings=new AppleVerificationSettings{AnisetteOrigins=[server.Origin],DeviceDirectory=Path.Combine(dataRoot,"apple-devices"),ExtraCaPem=null};
            var store=new AppleDeviceStateStore(settings.DeviceDirectory);
            var identity=store.LoadOrCreate(AppleDeviceStateStore.SlotName(0));
            identity.AdiPb="AQID";store.Save(AppleDeviceStateStore.SlotName(0),identity);

            var anisette=new AppleAnisetteClient(settings,store);
            var registrar=new AppleDeviceRegistrar(anisette);
            var verifier=new CountingAccountVerifier(2);
            var lab=new DataFileWorkspace(dataRoot,registrar,verifier,true);
            try
            {
                var input=Path.Combine(folder,"synthetic.txt");
                await File.WriteAllLinesAsync(input,Enumerable.Range(1,20).Select(i=>$"fixture{i}@example.invalid----synthetic-only"));

                // Run 1: finishes normally.
                var first=lab.StartLocal("self",input,true);
                var firstTask=lab.StartSimulation("self",first.Id,new FileSimulationRequest{Concurrency=1,UseDevicePool=true,DeviceMaxUses=10009,PublicHeaderReuse=5,PublicHeadersThroughProxy=false,DelayMs=1});
                var finished=await Finish(lab,firstTask.Id);
                if(finished.State!="Completed")throw new Exception("First task did not complete: "+finished.State+" "+finished.Error);
                var slotsAfterFirst=store.ExistingSlots();
                if(slotsAfterFirst.Length!=1)throw new Exception("First task created extra device slots: "+string.Join(",",slotsAfterFirst));
                if(finished.DevicesRegistered!=1)throw new Exception("First task should register exactly one device, got "+finished.DevicesRegistered);

                // Run 2: the user stops it early.
                var second=lab.StartLocal("self",input,true);
                var secondTask=lab.StartSimulation("self",second.Id,new FileSimulationRequest{Concurrency=1,UseDevicePool=true,DeviceMaxUses=10009,PublicHeaderReuse=5,PublicHeadersThroughProxy=false,DelayMs=400});
                var deadline=DateTime.UtcNow.AddSeconds(10);
                while(lab.Get("self",secondTask.Id).RowsClaimed==0&&DateTime.UtcNow<deadline)await Task.Delay(10);
                lab.Cancel("self",secondTask.Id);
                var stopped=await Finish(lab,secondTask.Id);
                if(stopped.State is not ("Cancelled" or "Completed" or "Failed"))throw new Exception("Stop did not settle: "+stopped.State);

                // Run 3: must reuse slot-0, not provision slot-1.
                var third=lab.StartLocal("self",input,true);
                var thirdTask=lab.StartSimulation("self",third.Id,new FileSimulationRequest{Concurrency=1,UseDevicePool=true,DeviceMaxUses=1000,PublicHeaderReuse=5,PublicHeadersThroughProxy=false,DelayMs=1});
                var final=await Finish(lab,thirdTask.Id);
                // The third task must rent the device that stayed in the pool: no registration at all.
                if(final.DevicesRegistered!=0)throw new Exception("Task after a stop registered "+final.DevicesRegistered+" device(s) instead of renting from the pool");
                if(final.DevicesReused<1)throw new Exception("Task after a stop did not reuse a pooled device");
                var slotsAfterThird=store.ExistingSlots();
                if(slotsAfterThird.Length!=1)throw new Exception("Task after a stop provisioned a new device slot: "+string.Join(",",slotsAfterThird));
                if(final.State!="Completed")throw new Exception("Third task did not complete: "+final.State+" "+final.Error);
                Console.WriteLine($"{{\"slots_after_finish\":{slotsAfterFirst.Length},\"slots_after_stop_and_restart\":{slotsAfterThird.Length},\"reused\":true}}");
            }
            finally{await lab.DisposeAsync();}
        }
        finally{Directory.Delete(folder,true);}
    }

    /// <summary>A pool that still holds leases (a hard stop) must hand its slots back instead of
    /// being dropped: otherwise the registrar keeps them "owned" and the next task provisions new
    /// identities from scratch.</summary>
    internal static async Task RunAbandonedPool()
    {
        var directory=Path.Combine(Path.GetTempPath(),"device-abandon-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        await using var server=await HeaderFixtureServer.StartAsync().ConfigureAwait(false);
        try
        {
            var settings=new AppleVerificationSettings{AnisetteOrigins=[server.Origin],DeviceDirectory=directory,ExtraCaPem=null};
            var store=new AppleDeviceStateStore(settings.DeviceDirectory);
            var identity=store.LoadOrCreate(AppleDeviceStateStore.SlotName(0));
            identity.AdiPb="AQID";store.Save(AppleDeviceStateStore.SlotName(0),identity);
            var anisette=new AppleAnisetteClient(settings,store);
            var registrar=new AppleDeviceRegistrar(anisette);
            var pool=new DevicePool(registrar,TimeSpan.Zero);
            pool.Configure(1,TimeSpan.Zero);

            // One live lease that is never disposed: this is the "stopped with work in flight" shape.
            var request=new DeviceRegistrationRequest("self","task",0,ProxyAddress:"socks5://198.51.100.91:1080",PublicHeadersThroughProxy:false,PublicHeaderReuse:5);
            var held=await pool.RentAsync(request,100,CancellationToken.None);
            if(held.Reused)throw new Exception("first rental cannot come from the idle queue");
            if(pool.Snapshot().Leased!=1)throw new Exception("Fixture did not lease the device");

            // A dirty pool cannot be reconfigured; the workspace abandons it and rebuilds.
            var refused=false;
            try{pool.Configure(1,TimeSpan.Zero);}catch(InvalidOperationException){refused=true;}
            if(!refused)throw new Exception("Dirty pool was reconfigured silently");
            await pool.AbandonAsync();
            var afterAbandon=pool.Snapshot();
            if(afterAbandon.Leased!=0||afterAbandon.Idle!=0)throw new Exception($"Abandoned pool still holds devices: leased={afterAbandon.Leased} idle={afterAbandon.Idle}");
            if(store.ExistingSlots().Length!=1)throw new Exception("Abandoning the pool destroyed or duplicated the identity: "+string.Join(",",store.ExistingSlots()));

            // The next pool must reuse the returned slot instead of provisioning a new identity.
            var rebuilt=new DevicePool(registrar,TimeSpan.Zero);
            rebuilt.Configure(1,TimeSpan.Zero);
            var reused=await rebuilt.RentAsync(request,100,CancellationToken.None);
            if(!string.Equals(reused.Device.Id,held.Device.Id,StringComparison.Ordinal))
                throw new Exception("Rebuilt pool provisioned a new identity instead of the returned slot");
            // A registrar-level reuse builds a fresh pool entry, so it is not an idle-queue reuse.
            if(reused.Reused)throw new Exception("registrar-cached device wrongly reported as an idle-queue reuse");
            await reused.DisposeAsync();
            var pooled=await rebuilt.RentAsync(request,100,CancellationToken.None);
            if(!pooled.Reused)throw new Exception("second rental from the same pool must come from the idle queue");
            if(!string.Equals(pooled.Device.Id,held.Device.Id,StringComparison.Ordinal))throw new Exception("idle reuse changed the identity");
            await pooled.DisposeAsync();
            await rebuilt.AbandonAsync();
            if(store.ExistingSlots().Length!=1)throw new Exception("Second abandon changed the slot set: "+string.Join(",",store.ExistingSlots()));
            Console.WriteLine("{\"abandoned_pool_returns_slots\":true,\"identities_kept\":1}");
        }
        finally{Directory.Delete(directory,true);}
    }

    /// <summary>Closing the process and reopening it must reuse the identities on disk
    /// (apple-devices/slot-N plus device-lifetimes.sqlite), not provision new ones.</summary>
    internal static async Task RunAcrossRestart()
    {
        var folder=Path.Combine(Path.GetTempPath(),"device-restart-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        await using var server=await HeaderFixtureServer.StartAsync().ConfigureAwait(false);
        try
        {
            var dataRoot=Path.Combine(folder,"data");
            var settings=new AppleVerificationSettings{AnisetteOrigins=[server.Origin],DeviceDirectory=Path.Combine(dataRoot,"apple-devices"),ExtraCaPem=null};
            var input=Path.Combine(folder,"synthetic.txt");
            await File.WriteAllLinesAsync(input,Enumerable.Range(1,12).Select(i=>$"fixture{i}@example.invalid----synthetic-only"));
            string firstDeviceId;

            // Phase 1: fresh process, one short task.
            {
                Directory.CreateDirectory(dataRoot);
                var store=new AppleDeviceStateStore(settings.DeviceDirectory);
                var identity=store.LoadOrCreate(AppleDeviceStateStore.SlotName(0));
                identity.AdiPb="AQID";store.Save(AppleDeviceStateStore.SlotName(0),identity);
                var anisette=new AppleAnisetteClient(settings,store);
                var lab=new DataFileWorkspace(dataRoot,new AppleDeviceRegistrar(anisette),new CountingAccountVerifier(1),true);
                try
                {
                    var source=lab.StartLocal("self",input,true);
                    var task=lab.StartSimulation("self",source.Id,new FileSimulationRequest{Concurrency=1,UseDevicePool=true,DeviceMaxUses=1000,PublicHeaderReuse=5,PublicHeadersThroughProxy=false,DelayMs=1});
                    var done=await Finish(lab,task.Id);
                    if(done.State!="Completed")throw new Exception("First run did not complete: "+done.State+" "+done.Error);
                }
                finally{await lab.DisposeAsync();}
                if(store.ExistingSlots().Length!=1)throw new Exception("First run produced "+store.ExistingSlots().Length+" slots");
                if(!File.Exists(store.LifecycleDatabasePath))throw new Exception("device lifetime database was never created");
                firstDeviceId=store.ExistingSlots().Single();
            }

            // Phase 2: brand-new objects over the same directory == EXE restart.
            {
                var store=new AppleDeviceStateStore(settings.DeviceDirectory);
                var anisette=new AppleAnisetteClient(settings,store);
                var lab=new DataFileWorkspace(dataRoot,new AppleDeviceRegistrar(anisette),new CountingAccountVerifier(1),true);
                try
                {
                    var source=lab.StartLocal("self",input,true);
                    var task=lab.StartSimulation("self",source.Id,new FileSimulationRequest{Concurrency=1,UseDevicePool=true,DeviceMaxUses=1000,PublicHeaderReuse=5,PublicHeadersThroughProxy=false,DelayMs=1});
                    var done=await Finish(lab,task.Id);
                    if(done.State!="Completed")throw new Exception("Second run did not complete: "+done.State+" "+done.Error);
                }
                finally{await lab.DisposeAsync();}
                var slots=store.ExistingSlots();
                if(slots.Length!=1)throw new Exception("Restart after a finish provisioned a new slot: "+string.Join(",",slots));
                Console.WriteLine($"{{\"restart_slots\":{slots.Length},\"lifetime_used\":\"{firstDeviceId}\",\"reused_after_restart\":true}}");
            }
        }
        finally{Directory.Delete(folder,true);}
    }

    private static async Task<DataFileView> Finish(DataFileWorkspace lab,string id,int seconds=60)
    {
        var view=lab.Get("self",id);var deadline=DateTime.UtcNow.AddSeconds(seconds);
        while(view.State=="Running"&&DateTime.UtcNow<deadline){await Task.Delay(20);view=lab.Get("self",id);}
        return view;
    }
}
