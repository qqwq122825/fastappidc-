using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
using OfflineFixtures;
internal static class HistoryCleanupChecks
{
    private sealed class SlowVerifier(int delayMs):IAccountVerifier
    {
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            if(request.Stages is { } stages)await stages.RunAsync("账号验证",ct=>Task.Delay(delayMs,ct),token);
            else await Task.Delay(delayMs,token);
            return new(AccountOutcome.PasswordCorrect,Evidence:new VerificationEvidence(200,"MOCK_OK","未执行","合成结果","",true));
        }
    }
    internal static async Task Run()
    {
        foreach(var ephemeral in new[]{true,false})
        {
            var folder=Path.Combine(Path.GetTempPath(),"history-cleanup-"+Guid.NewGuid().ToString("N"));
            var workspace=OfflineWorkspace.Create(folder,ephemeralHistory:ephemeral);
            var path=workspace.HistoryDatabasePath;
            try
            {
                if(!File.Exists(path))throw new Exception("History was not created (ephemeral="+ephemeral+")");
                await workspace.DisposeAsync();await workspace.DisposeAsync();
                if(File.Exists(path)==ephemeral)throw new Exception("Ephemeral cleanup or persistent-history preservation failed (ephemeral="+ephemeral+")");
                if(ephemeral&&new[]{"-wal","-shm","-journal"}.Any(suffix=>File.Exists(path+suffix)))throw new Exception("Temporary history sidecar left behind");
            }
            finally{await workspace.DisposeAsync();Directory.Delete(folder,true);}
        }
        var busyFolder=Path.Combine(Path.GetTempPath(),"history-cleanup-busy-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(busyFolder);
        var input=Path.Combine(busyFolder,"synthetic.txt");
        await File.WriteAllLinesAsync(input,Enumerable.Range(1,20).Select(i=>$"fixture{i}@example.invalid----synthetic-only"));
        var busy=OfflineWorkspace.Create(busyFolder,accountVerifier:new SlowVerifier(500),ephemeralHistory:true);
        var busyHistory=busy.HistoryDatabasePath;
        try
        {
            var source=busy.StartLocal("self",input,true);
            var task=busy.StartSimulation("self",source.Id,new FileSimulationRequest{Concurrency=2,UseDevicePool=false,PublicHeaderReuse=5,DeviceMaxUses=29,DelayMs=0});
            var deadline=DateTime.UtcNow.AddSeconds(10);
            while(busy.Get("self",task.Id).RowsClaimed==0&&DateTime.UtcNow<deadline)await Task.Delay(10);
            if(busy.Get("self",task.Id).RowsClaimed==0)throw new Exception("Busy-close fixture never claimed work");
            await busy.DisposeAsync();await busy.DisposeAsync();
            if(File.Exists(busyHistory))throw new Exception("Busy-close temporary history left behind");
            if(!File.Exists(input)||!Directory.EnumerateFiles(busyFolder,"results.sqlite",SearchOption.AllDirectories).Any())throw new Exception("Cleanup deleted input or result data");
        }
        finally{await busy.DisposeAsync();Directory.Delete(busyFolder,true);}
    }
}
