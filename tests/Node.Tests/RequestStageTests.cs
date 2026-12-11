using OfflineFixtures;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;

internal static class RequestStageTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Each request gets fresh timeout; three requests may exceed one budget",async()=>
        {
            var runner=new RequestStageRunner(TimeSpan.FromMilliseconds(300));var clock=System.Diagnostics.Stopwatch.StartNew();for(var i=0;i<3;i++)await runner.RunAsync("fixture/step"+i,ct=>Task.Delay(180,ct),default);Check(clock.ElapsedMilliseconds>300,"not an aggregate workflow deadline");
        });
        yield return ("Stage timeout identifies exact step; user cancellation remains cancellation",async()=>
        {
            var runner=new RequestStageRunner(TimeSpan.FromMilliseconds(40));try{await runner.RunAsync("验证/第二步",ct=>Task.Delay(500,ct),default);throw new Exception("missing timeout");}catch(RequestStageTimeoutException error){Check(error.Stage=="验证/第二步"&&error.Message.Contains("0.04秒"),"safe stage and configured budget");}
            using var stop=new CancellationTokenSource(10);try{await runner.RunAsync("注册/取消",ct=>Task.Delay(500,ct),stop.Token);throw new Exception("missing cancellation");}catch(OperationCanceledException){}
        });
        yield return ("Live view reports concurrent request stages and clears them at terminal state",async()=>
        {
            var root=Path.Combine(Path.GetTempPath(),"request-stage-live-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);var source=Path.Combine(root,"fixture.txt");await File.WriteAllTextAsync(source,"one----MockOnly\ntwo----MockOnly");using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new UniqueRegistrar(),new Verifier(1,600));var ready=lab.StartLocal("self",source,true);var id=lab.StartSimulation("self",ready.Id,new(){UseDevicePool=true,DeviceCooldownSeconds=0,Concurrency=2,ProxyTimeoutSeconds=2}).Id;var deadline=DateTime.UtcNow.AddSeconds(5);DataFileView view;do{view=lab.Get("self",id);if(view.ActiveStages.GetValueOrDefault("验证/步骤1")==2)break;Check(DateTime.UtcNow<deadline,"live stage counter deadline");await Task.Delay(10);}while(true);Check(view.ActiveStages["验证/步骤1"]==2,"two workers were not visible in the same stage");var done=await Wait(lab,id);Check(done.State=="Completed"&&done.ActiveStages.Count==0,"terminal stage counters not cleared");
        });
        yield return ("Wrapped transport failures retain the actionable inner reason",()=>
        {
            var reason=RequestStageRunner.SafeReason(new InvalidOperationException("outer operation failed",new HttpRequestException("proxy connect failed",new IOException("connection reset"))));
            // The message and the whole inner chain must survive; only the wrapper wording changed.
            Check(reason.Contains("outer operation failed")&&reason.Contains("HTTP/")&&reason.Contains("proxy connect failed")&&reason.Contains("connection reset"),reason);return Task.CompletedTask;
        });
        yield return ("Registration and verification use fresh request stages, not one task budget",async()=>
        {
            var (lab,ready)=Workspace(new Registrar(3,420),new Verifier(3,420));using(lab){var done=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){UseDevicePool=true,DeviceCooldownSeconds=0,Concurrency=1,ProxyTimeoutSeconds=1}).Id);Check(done.State=="Completed"&&done.Counts["PasswordCorrect"]==1&&done.ElapsedMs>2000&&done.RequestStageTimeoutSeconds==1,"six sub-second requests complete even when total exceeds1s");}
        });
        yield return ("Debug verification stage timeout stores exact phase and never invents HTTP status",async()=>
        {
            var (lab,ready)=Workspace(new Registrar(1,1),new Verifier(2,1,2));using(lab){var done=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){DebugMode=true,UseDevicePool=true,DeviceCooldownSeconds=0,Concurrency=1,ProxyTimeoutSeconds=1,DeferredTimeoutLimit=0}).Id);var row=lab.Page("self",done.Id,"all",1,100).Rows.Single();Check(done.State=="Completed"&&row.Status=="Timeout"&&row.HttpStatus is null&&row.BusinessCode=="STAGE_TIMEOUT"&&row.TimeoutDetail.Contains("验证/第二步")&&row.TimeoutDetail.Contains("1秒")&&done.DeviceUsesStarted==1,"timeout evidence and use retained");}
        });
        yield return ("Registration timeout keeps retrying before claiming an account until explicit stop",async()=>
        {
            var registrar=new Registrar(2,1,2);var (lab,ready)=Workspace(registrar,new Verifier(1,1));using(lab){var task=lab.StartSimulation("self",ready.Id,new(){KeepPreparingDevices=false,UseDevicePool=true,Concurrency=1,ProxyTimeoutSeconds=1,ProxyRetryCount=0});var deadline=DateTime.UtcNow.AddSeconds(5);while(registrar.Discarded<2){Check(DateTime.UtcNow<deadline,"registration retry deadline");await Task.Delay(20);}var live=lab.Get("self",task.Id);Check(live.State=="Running"&&live.RowsCommitted==0&&live.RowsFinished==0&&live.DeviceUsesStarted==0,"registration timeout stopped task or claimed an account");Check(live.LatestIssue.Contains("注册/第二步"),"live retry status lost exact failed stage");lab.Cancel("self",task.Id);var done=await Wait(lab,task.Id);Check(done.State=="Cancelled"&&done.RowsCommitted==0&&done.DeviceRegistering==0&&done.DeviceLeased==0,"only explicit stop may end the retrying task");}
        });
        yield return ("EOF cancels unprepared worker without inventing preparation failure or blank-device rows",async()=>
        {
            var root=Path.Combine(Path.GetTempPath(),"request-stage-partial-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);var source=Path.Combine(root,"fixture.txt");await File.WriteAllTextAsync(source,"one----MockOnly\ntwo----MockOnly\nthree----MockOnly");using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new PartialRegistrar(),new Verifier(1,1));var ready=lab.StartLocal("self",source,true);var done=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){KeepPreparingDevices=false,UseDevicePool=true,DeviceCooldownSeconds=0,Concurrency=2,ProxyTimeoutSeconds=1,ProxyRetryCount=0}).Id);var rows=lab.Page("self",done.Id,"all",1,100).Rows;Check(done.State=="Completed"&&done.RowsCommitted==3&&done.DevicePreparationFailures==0&&done.DeviceRegistering==0&&done.DeviceLeased==0&&rows.All(row=>row.DeviceId.Length>0),$"state={done.State} committed={done.RowsCommitted} prepFailures={done.DevicePreparationFailures} rows={rows.Count} blank={rows.Count(row=>row.DeviceId.Length==0)} error={done.Error}");
        });
    }
    private static void Check(bool condition,string message){if(!condition)throw new InvalidOperationException(message);}
    private static (DataFileWorkspace Lab,DataFileView Ready) Workspace(IDeviceRegistrar registrar,IAccountVerifier verifier)
    {
        var root=Path.Combine(Path.GetTempPath(),"request-stage-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);var source=Path.Combine(root,"fixture.txt");File.WriteAllText(source,"fixture----MockOnly\n");var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),registrar,verifier);return(lab,lab.StartLocal("self",source,true));
    }
    private static async Task<DataFileView> Wait(DataFileWorkspace lab,string id)
    {
        var end=DateTime.UtcNow.AddSeconds(10);while(true){var view=lab.Get("self",id);if(view.State!="Running")return view;Check(DateTime.UtcNow<end,"fixture deadline");await Task.Delay(10);}
    }
    private static string Name(string prefix,int step)=>prefix+(step==2?"第二步":"步骤"+step);
    private sealed class Registrar(int count,int delay,int slow=0):IDeviceRegistrar
    {
        public int Discarded;
        public async Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)
        {
            var stages=request.Stages??throw new InvalidOperationException("missing request stages");for(var i=1;i<=count;i++)await stages.RunAsync(Name("注册/",i),ct=>Task.Delay(i==slow?2000:delay,ct),token);return new("fixture-device",DateTimeOffset.UtcNow);
        }
        public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
        public Task DiscardRegistrationAsync(DeviceRegistrationRequest request,CancellationToken token){Interlocked.Increment(ref Discarded);return Task.CompletedTask;}
    }
    private sealed class Verifier(int count,int delay,int slow=0):IAccountVerifier
    {
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            var stages=request.Stages??throw new InvalidOperationException("missing request stages");for(var i=1;i<=count;i++)await stages.RunAsync(Name("验证/",i),ct=>Task.Delay(i==slow?2000:delay,ct),token);return new(AccountOutcome.PasswordCorrect);
        }
    }
    private sealed class UniqueRegistrar:IDeviceRegistrar
    {
        public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)=>Task.FromResult(new RegisteredDevice("live-device-"+request.WorkerSlot,DateTimeOffset.UtcNow));
        public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
    }
    private sealed class PartialRegistrar:IDeviceRegistrar
    {
        private readonly TaskCompletionSource slotZeroEntered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)
        {
            if(request.WorkerSlot==0){slotZeroEntered.TrySetResult();await request.Stages!.RunAsync("注册/部分工作槽",ct=>Task.Delay(2000,ct),token);}
            else await slotZeroEntered.Task.WaitAsync(token);
            return new("fixture-device-"+request.WorkerSlot,DateTimeOffset.UtcNow);
        }
        public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
    }
}
