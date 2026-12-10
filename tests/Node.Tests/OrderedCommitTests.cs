using OfflineFixtures;
using System.Diagnostics;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;

/// <summary>Ordered-commit regressions: one row that never returns must not stop every later row
/// from being persisted, and an unrecognized business response must keep its code and server text.</summary>
internal static class OrderedCommitTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("A row that never returns cannot block the ordered commit prefix",NeverReturns);
        yield return ("Stop keeps results that already returned without a contiguous prefix",StopBackfill);
        yield return ("Stop closes account admission and drains only rows already claimed",StopClosesAdmission);
        yield return ("Pause closes account admission while claimed rows finish and commit",PauseClosesAdmission);
        yield return ("Unrecognized business code keeps its code and server text, not a generic error",BusinessText);
        yield return ("Placeholder recovery resolves the right source row after a start row offset",StartRowRecovery);
    }

    private static async Task NeverReturns()
    {
        var root=NewRoot();var source=BuildSource(root,8);
        var hungVerifier=new HungRowVerifier(3);
        using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new NoDeviceRegistrar(),hungVerifier);
        try
        {
            var ready=lab.StartLocal("self",source,true);
            var started=lab.StartSimulation("self",ready.Id,new(){Concurrency=8,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=2});
            var released=await Until(()=>lab.Get("self",started.Id).RowsCommitted>=8,TimeSpan.FromSeconds(9));
            var view=lab.Get("self",started.Id);
            Console.WriteLine($"  NEVER_RETURNS state={view.State} committed={view.RowsCommitted} finished={view.RowsFinished} recovered={view.RowsRecovered} issue={view.LatestIssue} error={view.Error}");
            Check(view.State=="Running"&&released,"row three must not hold back rows four to eight");
            Check(view.RowsRecovered==1,"exactly one row is a placeholder: "+view.RowsRecovered);
            Check(view.Counts["PasswordCorrect"]==7&&view.Counts["Other"]==1,"seven real outcomes plus one placeholder");
            var row=lab.Page("self",started.Id,"all",1,100).Rows.Single(x=>x.LineNumber==3);
            Check(row.Account=="account3"&&row.Password=="MockOnly3","placeholder still carries the original account/password bytes");
            Check(row.Status=="Other"&&row.Reason.Contains("超过")&&row.Reason.Contains("未获得业务结论"),"placeholder reason: "+row.Reason);
            Check(row.HttpStatus is null&&row.BusinessCode=="ROW_NOT_RETURNED","placeholder is never a password verdict");
        }
        finally { hungVerifier.Release.TrySetResult(); }
    }

    private static async Task StopBackfill()
    {
        var root=NewRoot();var source=BuildSource(root,6);
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new NoDeviceRegistrar(),new GatedFirstRowVerifier(gate));
        var ready=lab.StartLocal("self",source,true);
        var started=lab.StartSimulation("self",ready.Id,new(){Concurrency=6,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=3600});
        await Until(()=>lab.Get("self",started.Id).RowsFinished>=5,TimeSpan.FromSeconds(9));
        Check(lab.Get("self",started.Id).RowsCommitted==0,"fixture must still wait for physical row one");
        var stopping=lab.Cancel("self",started.Id);
        Check(stopping.State=="Running"&&stopping.Stopping,"stop first closes admission and enters a draining state");
        gate.TrySetResult();
        var ended=await Terminal(lab,started.Id);
        Check(ended.State=="Cancelled","stop is terminal");
        Check(ended.RowsCommitted==6,"all rows claimed before stop are persisted: "+ended.RowsCommitted);
        Check(ended.RowsRecovered==0&&ended.Counts["Other"]==0&&ended.Counts["PasswordCorrect"]==6,"graceful stop must not invent placeholders");
        var rows=lab.Page("self",ended.Id,"all",1,100).Rows;
        Check(rows.Count==6&&rows.Select(x=>x.LineNumber).OrderBy(x=>x).SequenceEqual(new long[]{1,2,3,4,5,6}),"all six rows are readable");
        Check(rows.Single(x=>x.LineNumber==1).Status=="PasswordCorrect","the in-flight first row finished normally");
        Check(ended.Error.Contains("已领取的账号均已完成"),"terminal message explains the drain: "+ended.Error);
    }

    private static async Task StopClosesAdmission()
    {
        var root=NewRoot();var source=BuildSource(root,20);var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var verifier=new GatedAllVerifier(gate);
        using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new NoDeviceRegistrar(),verifier);var ready=lab.StartLocal("self",source,true);
        var started=lab.StartSimulation("self",ready.Id,new(){Concurrency=2,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=30});
        Check(await Until(()=>Volatile.Read(ref verifier.Started)==2,TimeSpan.FromSeconds(5)),"two workers did not claim their initial rows");
        var stopping=lab.Cancel("self",started.Id);Check(stopping.Stopping&&stopping.State=="Running","stop did not enter the cooperative drain state");
        await Task.Delay(150);Check(Volatile.Read(ref verifier.Started)==2,"a worker claimed another account after stop");
        gate.TrySetResult();var ended=await Terminal(lab,started.Id);
        Check(ended.State=="Cancelled"&&ended.RowsCommitted==2&&ended.RowsRecovered==0,"only the two claimed rows should finish");
        Check(ended.Counts["PasswordCorrect"]==2&&ended.Counts["Other"]==0,"drain must not manufacture Other rows");
    }

    private static async Task PauseClosesAdmission()
    {
        var root=NewRoot();var source=BuildSource(root,20);var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var verifier=new GatedAllVerifier(gate);
        using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new NoDeviceRegistrar(),verifier);var ready=lab.StartLocal("self",source,true);
        var started=lab.StartSimulation("self",ready.Id,new(){Concurrency=2,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=30});
        Check(await Until(()=>Volatile.Read(ref verifier.Started)==2,TimeSpan.FromSeconds(5)),"two workers did not claim their initial rows");
        var paused=lab.Pause("self",started.Id,true);Check(paused.Paused&&paused.State=="Running","pause did not close admission");
        await Task.Delay(150);Check(Volatile.Read(ref verifier.Started)==2,"a worker claimed another account after pause");
        gate.TrySetResult();
        Check(await Until(()=>lab.Get("self",started.Id).RowsCommitted==2,TimeSpan.FromSeconds(5)),"claimed rows did not commit while paused");
        await Task.Delay(150);var drained=lab.Get("self",started.Id);
        Check(drained.Paused&&Volatile.Read(ref verifier.Started)==2&&drained.Counts["PasswordCorrect"]==2&&drained.Counts["Other"]==0,"pause must drain exactly the claimed rows without placeholders");
        lab.Pause("self",started.Id,false);var ended=await Terminal(lab,started.Id);
        Check(ended.State=="Completed"&&ended.RowsCommitted==20&&ended.RowsRecovered==0,"resume must finish the remaining rows");
    }

    private static async Task BusinessText()
    {
        var root=NewRoot();var source=BuildSource(root,4);
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new NoDeviceRegistrar(),new GatedFirstRowVerifier(gate,other:true));
        var ready=lab.StartLocal("self",source,true);
        var started=lab.StartSimulation("self",ready.Id,new(){Concurrency=4,DelayMs=1,ValidateRowFormat=false});
        await Until(()=>lab.Get("self",started.Id).RowsFinished>=3,TimeSpan.FromSeconds(9));
        var live=lab.Page("self",started.Id,"all",1,100);
        Check(live.LiveCache,"live rows are the ones an operator sees while a task runs");
        var row=live.Rows.Single(x=>x.LineNumber==2);
        Check(row.BusinessCode=="EC:-23778","business code is preserved: "+row.BusinessCode);
        Check(row.Ec==-23778,"structured EC is preserved");
        Check(row.Stage==0,"stage init is preserved");
        Check(row.Reason.Contains("-23778")&&row.Reason.Contains("Try again"),"server text stays visible: "+row.Reason);
        Check(!row.Reason.Contains("软件错误"),"no generic replacement text: "+row.Reason);
        Check(!row.Reason.Contains("errors.txt"),"business response is shown directly without a fatal-log pointer");
        gate.TrySetResult();
        var done=await Terminal(lab,started.Id);
        Check(done.State=="Completed"&&done.RowsCommitted==4,"task completes");
        var durable=lab.Page("self",done.Id,"all",1,100).Rows.Single(x=>x.LineNumber==2);
        Check(durable.Reason.Contains("-23778")&&durable.BusinessCode=="EC:-23778","durable row keeps code and text too");
        var errors=Path.Combine(Path.Combine(root,"data"),done.ResultDirectory,"errors.txt");
        Check(!File.Exists(errors),"business codes do not create the fatal program-error log");
    }

    private static async Task StartRowRecovery()
    {
        var root=NewRoot();var source=BuildSource(root,12);
        var hungVerifier=new HungRowVerifier(6);
        using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),new NoDeviceRegistrar(),hungVerifier);
        try
        {
            var ready=lab.StartLocal("self",source,true);
            var started=lab.StartSimulation("self",ready.Id,new(){StartRow=5,Concurrency=8,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=2});
            var released=await Until(()=>lab.Get("self",started.Id).RowsCommitted>=8,TimeSpan.FromSeconds(9));
            Check(released,"selected rows five to twelve commit past the hung sixth row");
            var view=lab.Get("self",started.Id);
            Check(view.RowsRecovered==1&&view.Counts["PasswordCorrect"]==7,"one placeholder among eight selected rows");
            var rows=lab.Page("self",started.Id,"all",1,100).Rows;
            var placeholder=rows.Single(x=>x.Status=="Other");
            Check(placeholder.LineNumber==6,"placeholder is the physical sixth line: "+placeholder.LineNumber);
            Check(placeholder.Account=="account6"&&placeholder.Password=="MockOnly6","start-row prelude is not misread: "+placeholder.Account+"/"+placeholder.Password);
            Check(rows.Select(x=>x.LineNumber).OrderBy(x=>x).SequenceEqual(new long[]{5,6,7,8,9,10,11,12}),"only the selected range is indexed");
            Check(view.State=="Running"&&view.RowsCommitted==8,"recovered prefix remains available while the deliberately hung fixture is active");
        }
        finally { hungVerifier.Release.TrySetResult(); }
    }

    private static string NewRoot(){var dir=Path.Combine(Path.GetTempPath(),"ordered-commit-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);return dir;}
    private static string BuildSource(string root,int rows){var path=Path.Combine(root,"fixture.txt");File.WriteAllLines(path,Enumerable.Range(1,rows).Select(i=>$"account{i}----MockOnly{i}"));return path;}
    private static void Check(bool condition,string message){if(!condition)throw new InvalidOperationException(message);}
    private static async Task<bool> Until(Func<bool> condition,TimeSpan budget)
    {
        var clock=Stopwatch.StartNew();
        while(clock.Elapsed<budget){if(condition())return true;await Task.Delay(20);}
        return condition();
    }
    private static async Task<DataFileView> Terminal(DataFileWorkspace lab,string id)
    {
        var clock=Stopwatch.StartNew();
        while(clock.Elapsed<TimeSpan.FromSeconds(9)){var view=lab.Get("self",id);if(view.State!="Running")return view;await Task.Delay(20);}
        throw new InvalidOperationException("task did not reach a terminal state");
    }

    private sealed class NoDeviceRegistrar:IDeviceRegistrar
    {
        public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)=>Task.FromResult(new RegisteredDevice("baseid-"+request.WorkerSlot,DateTimeOffset.UtcNow,null,"fixture","fixture"));
        public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
    }

    /// <summary>One physical row never returns until the task is stopped: the ordered prefix must move on.</summary>
    private sealed class HungRowVerifier(long hung):IAccountVerifier
    {
        public TaskCompletionSource Release {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            if(request.Record.LineNumber==hung)await Release.Task.WaitAsync(token);
            return new(AccountOutcome.PasswordCorrect,false,new VerificationEvidence(200,"TEST_OK"));
        }
    }

    /// <summary>Row one holds the commit prefix; row two can answer with an unknown Apple business code.</summary>
    private sealed class GatedFirstRowVerifier(TaskCompletionSource gate,bool other=false):IAccountVerifier
    {
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            if(request.Record.LineNumber==1)await gate.Task.WaitAsync(token);
            if(other&&request.Record.LineNumber==2)
            {
                var evidence=new VerificationEvidence(200,"EC:-23778","未执行","ec=-23778 This action could not be completed. Try again."){Stage=0,Ec=-23778};
                var result=new AccountVerificationResult(AccountOutcome.Other,Evidence:evidence);
                return result with{Evidence=SoftwareDiagnostics.Final(result)};
            }
            return new(AccountOutcome.PasswordCorrect,false,new VerificationEvidence(200,"TEST_OK"));
        }
    }

    private sealed class GatedAllVerifier(TaskCompletionSource gate):IAccountVerifier
    {
        public int Started;
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            Interlocked.Increment(ref Started);await gate.Task.WaitAsync(token);
            return new(AccountOutcome.PasswordCorrect,false,new VerificationEvidence(200,"TEST_OK"));
        }
    }
}
