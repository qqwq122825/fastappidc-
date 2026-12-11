using System.Reflection;
using Node.Contracts;
using Node.Engine;
internal static class ReadAheadWindowChecks
{
    internal static void Run()
    {
        var method=typeof(DataFileWorkspace).GetMethod("ReadAheadCapacity",BindingFlags.NonPublic|BindingFlags.Static)!;
        const long sixteenGiB=16L*1024*1024*1024;
        int Window(FileSimulationRequest request)=>(int)method.Invoke(null,new object?[]{request,sixteenGiB})!;
        var legacy=Window(new FileSimulationRequest{Concurrency=4000});
        var bounded=Window(new FileSimulationRequest{Concurrency=4000,MaxBufferedRows=100000});
        var defaulted=Window(new FileSimulationRequest{Concurrency=4000,MaxBufferedRows=FileSimulationRequest.DefaultMaxBufferedRows});
        var belowFloor=Window(new FileSimulationRequest{Concurrency=4000,MaxBufferedRows=1});
        var aboveCeiling=Window(new FileSimulationRequest{Concurrency=4000,MaxBufferedRows=int.MaxValue});
        if(legacy!=33554432)throw new Exception("Legacy adaptive window changed: "+legacy);
        if(bounded!=100000)throw new Exception("Explicit bound was not honored: "+bounded);
        if(defaulted!=FileSimulationRequest.DefaultMaxBufferedRows)throw new Exception("Default bound was not honored: "+defaulted);
        if(belowFloor!=100000)throw new Exception("Below-floor request must clamp to the minimum shard, got "+belowFloor);
        if(aboveCeiling>100000000)throw new Exception("Above-ceiling request escaped the safety cap: "+aboveCeiling);
        if(!(bounded<legacy))throw new Exception("Bounded window is not smaller than the adaptive window");
        try
        {
            var folder=Path.Combine(Path.GetTempPath(),"read-window-validate-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
            try
            {
                using var lab=OfflineFixtures.OfflineWorkspace.Create(Path.Combine(folder,"data"));
                var input=Path.Combine(folder,"one.txt");File.WriteAllText(input,"fixture@example.invalid----synthetic-only\n");
                var source=lab.StartLocal("self",input,true);
                try{lab.StartSimulation("self",source.Id,new(){Concurrency=1,MaxBufferedRows=99999,DelayMs=1});throw new Exception("Out-of-range read-ahead bound was accepted");}
                catch(ArgumentException){}
            }
            finally{Directory.Delete(folder,true);}
        }
        catch(ArgumentException){}
    }
}
