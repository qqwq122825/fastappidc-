using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;

internal static class WebReviewTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Web review triggers only exact structured au=repair, never reason text",async()=>
        {
            var reviewer=new Reviewer();var flow=new WebReviewCoordinator(reviewer);
            foreach(var au in new string?[]{null,"","repairx","REPAIR"," repair "})
            {
                var primary=new AccountVerificationResult(AccountOutcome.TwoFactor,Evidence:new(202,"au=repair","未执行","au=repair"),Au:au);
                Check(await flow.ReviewAsync(Request() with{Primary=primary},default)==primary,"non-trigger unchanged");
            }
            Check(reviewer.Calls==0,"no speculative web call");
        });
        yield return ("au=repair default Web seam reads no credentials and never fabricates success",async()=>
        {
            var primary=Primary();var value=await new WebReviewCoordinator(new NotConfiguredWebReviewVerifier()).ReviewAsync(Request() with{Primary=primary},default);
            Check(value.Outcome==AccountOutcome.TwoFactor&&value.Au=="repair"&&value.Evidence is {WebReview:"接口未接入",HttpStatus:202,BusinessCode:"PRIMARY"},"primary classification/HTTP retained");
            Check(value.Evidence!.Reason.Contains("au=repair"),"safe trigger evidence");
        });
        yield return ("Web HTTP seam exposes only record/proxy/stages/primary, no device context",async()=>
        {
            var reviewer=new Reviewer{Action=async (r,t)=>{for(var i=0;i<3;i++)await r.Stages!.RunAsync("Web复核/请求"+i,ct=>Task.Delay(90,ct),t);return new(WebReviewOutcome.Reviewed,"复核流程结束，仍需用户完成二次验证。");}};
            var primary=Primary() with{RetireDevice=true};var request=Request() with{Primary=primary};var clock=System.Diagnostics.Stopwatch.StartNew();var value=await new WebReviewCoordinator(reviewer).ReviewAsync(request,default);
            Check(reviewer.Last==request&&clock.ElapsedMilliseconds>150,"same context, not one workflow timeout");
            Check(value.Outcome==AccountOutcome.TwoFactor&&value.RetireDevice&&value.Evidence?.WebReview=="已复核","review completed is NOT login/MFA success");
        });
        yield return ("Web per-stage timeout remains TwoFactor with exact timeout phase",async()=>
        {
            var reviewer=new Reviewer{Action=async(r,t)=>{await r.Stages!.RunAsync("Web复核/第二步",ct=>Task.Delay(1000,ct),t);return new(WebReviewOutcome.Reviewed);}};
            var value=await new WebReviewCoordinator(reviewer).ReviewAsync(Request() with{Stages=new(TimeSpan.FromMilliseconds(30))},default);
            Check(value.Outcome==AccountOutcome.TwoFactor&&value.Evidence is {WebReview:"复核超时",HttpStatus:202}&&value.Evidence.TimeoutDetail.Contains("Web复核/第二步"),"no invented password success or primary HTTP timeout");
        });
        yield return ("Web stop cancellation propagates and exception bodies are never persisted",async()=>
        {
            var reviewer=new Reviewer{Action=async(r,t)=>{await Task.Delay(1000,t);return new(WebReviewOutcome.Reviewed);}};
            using(var stop=new CancellationTokenSource(15)){try{await new WebReviewCoordinator(reviewer).ReviewAsync(Request(),stop.Token);throw new Exception("cancellation swallowed");}catch(OperationCanceledException){}}
            reviewer.Action=(_,_)=>throw new InvalidOperationException("SECRET_COOKIE_RESPONSE_BODY");
            var failed=await new WebReviewCoordinator(reviewer).ReviewAsync(Request(),default);
            Check(failed.Outcome==AccountOutcome.TwoFactor&&failed.Evidence?.WebReview=="复核失败"&&!failed.Evidence.Reason.Contains("SECRET"),"safe bounded error, original second-factor requirement retained");
        });
        yield return ("Device cooldown starts after primary and overlaps independent Web HTTP review",async()=>
        {
            long reviewFinished=0;var verifier=new TimedVerifier();var reviewer=new Reviewer{Action=async(r,t)=>{if(r.Record.LineNumber==1){await Task.Delay(1300,t);reviewFinished=System.Diagnostics.Stopwatch.GetTimestamp();}return new(WebReviewOutcome.Reviewed);}};
            var dir=Path.Combine(Path.GetTempPath(),"web-protocol-cooldown-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var source=Path.Combine(dir,"2.txt");await File.WriteAllTextAsync(source,"fixture----MockOnly1\nfixture----MockOnly2\n");
            using var lab=new DataFileWorkspace(Path.Combine(dir,"data"),new Registrar(),verifier,reviewer);var ready=lab.StartLocal("self",source,true);var done=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){UseDevicePool=true,DeviceCooldownSeconds=1,Concurrency=1,SkipAfterAccountSuccess=true,VerifyWeb=true}).Id);
            var afterWeb=System.Diagnostics.Stopwatch.GetElapsedTime(reviewFinished,verifier.Starts[1]).TotalMilliseconds;
            Check(done.RowsCommitted==2&&done.Counts["TwoFactor"]==2&&done.AccountsSucceeded==0&&done.DeviceUsesStarted==2,"only two primary device uses, no Web usage/success count");
            Check(afterWeb>=0&&afterWeb<400,"no extra1s device cooldown after1300ms Web; actualMs="+afterWeb);
            Console.WriteLine($"WEB_PROTOCOL_COOLDOWN primaryUses=2 webCalls=2 nextPrimaryAfterWebMs={afterWeb:0.###} deviceCooldownSeconds=1 webFirstWaitMs=1300");
        });
        yield return ("Web protocol request type cannot expose device or nested primary device context",()=>
        {
            var fields=typeof(WebReviewRequest).GetProperties();Check(fields.Select(p=>p.Name).Order().SequenceEqual(new[]{"Primary","ProxyAddress","Record","Stages"}),"explicit protocol-only boundary");Check(fields.All(p=>p.PropertyType!=typeof(RegisteredDevice)&&p.PropertyType!=typeof(AccountVerificationRequest)),"no device or wrapped primary request");return Task.CompletedTask;
        });
        yield return ("Stop during Web review returns device and records no false timeout or result",async()=>
        {
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var reviewer=new Reviewer{Action=async(r,t)=>{entered.TrySetResult();await Task.Delay(10000,t);return new(WebReviewOutcome.Reviewed);}};
            var (lab,ready,_)=Workspace(reviewer);using(lab)
            {
                var job=lab.StartSimulation("self",ready.Id,new(){UseDevicePool=true,Concurrency=1,VerifyWeb=true});await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));lab.Cancel("self",job.Id);var done=await Wait(lab,job.Id);
                Check(done.State=="Cancelled"&&done.RowsCommitted==0&&done.Counts["Timeout"]==0&&done.DeviceLeased==0&&done.DeviceUsesStarted==1,"unfinished input remains resumable, not fake timeout");
            }
        });
        yield return ("Web review evidence persists in row/history, while non-trigger rows remain untouched",async()=>
        {
            var dir=Path.Combine(Path.GetTempPath(),"web-review-history-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var source=Path.Combine(dir,"100.txt");await File.WriteAllLinesAsync(source,Enumerable.Range(0,100).Select(i=>$"fixture{i}----MockOnly"));string id;DataFileRow[] rows;
            using(var lab=new DataFileWorkspace(Path.Combine(dir,"data"))){var ready=lab.StartLocal("self",source,true);var job=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){Concurrency=10,DelayMs=1,SuccessPercent=0,VerifyWeb=true}).Id);id=job.Id;rows=lab.Page("self",id,"all",1,100).Rows.ToArray();Check(job.WebReviewContractVersion==2&&rows.Any(r=>r.Status=="TwoFactor")&&rows.Where(r=>r.Status=="TwoFactor").All(r=>r.WebReview=="接口未接入")&&rows.Where(r=>r.Status!="TwoFactor").All(r=>r.WebReview=="未执行"),"structured trigger only, including no-device local tasks");}
            using var reopened=new DataFileWorkspace(Path.Combine(dir,"data"));Check(reopened.Page("self",id,"all",1,100).Rows.SequenceEqual(rows),"read-only history preserves review evidence after restart");
        });
        yield return ("Web review is off by default so SPD/GSA classification stays primary",async()=>
        {
            var reviewer=new Reviewer();var (lab,ready,_)=Workspace(reviewer);using(lab)
            {
                var done=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){UseDevicePool=true,Concurrency=1}).Id);
                Check(done.RowsCommitted==1&&reviewer.Calls==0,"default must not open Web review");
                var row=lab.Page("self",done.Id,"all",1,100).Rows.Single();
                Check(row.Status=="PasswordCorrect"&&row.WebReview=="未执行","primary result retained");
            }
        });
    }
    private static AccountVerificationResult Primary()=>new(AccountOutcome.PasswordCorrect,Evidence:new(202,"PRIMARY","未执行","需要二次验证",IsSimulated:true),Au:"repair");
    private static WebReviewRequest Request()=>new(new("DOES_NOT_EXIST",1,0,1),"fixture-proxy",new(TimeSpan.FromMilliseconds(150)),Primary());
    private static void Check(bool ok,string text){if(!ok)throw new InvalidOperationException(text);}
    private static (DataFileWorkspace,DataFileView,string) Workspace(IWebReviewVerifier reviewer)
    {
        var dir=Path.Combine(Path.GetTempPath(),"web-review-worker-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var source=Path.Combine(dir,"1.txt");File.WriteAllText(source,"fixture----MockOnly\n");var lab=new DataFileWorkspace(Path.Combine(dir,"data"),new Registrar(),new Verifier(),reviewer);return(lab,lab.StartLocal("self",source,true),dir);
    }
    private static async Task<DataFileView> Wait(DataFileWorkspace lab,string id)
    {
        var until=DateTime.UtcNow.AddSeconds(10);while(true){var v=lab.Get("self",id);if(v.State!="Running")return v;Check(DateTime.UtcNow<until,"finite worker test");await Task.Delay(10);}
    }
    private sealed class Registrar:IDeviceRegistrar
    {
        public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken t)=>Task.FromResult(new RegisteredDevice("fixture-device",DateTimeOffset.UtcNow));
        public Task RetireAsync(RegisteredDevice d,CancellationToken t)=>Task.CompletedTask;
    }
    private sealed class Verifier:IAccountVerifier
    {
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken t)=>Task.FromResult(Primary());
    }
    private sealed class TimedVerifier:IAccountVerifier
    {
        public List<long> Starts=[];
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken t){Starts.Add(System.Diagnostics.Stopwatch.GetTimestamp());return Task.FromResult(Primary());}
    }
    private sealed class Reviewer:IWebReviewVerifier
    {
        public int Calls;public WebReviewRequest Last;
        public Func<WebReviewRequest,CancellationToken,Task<WebReviewResult>> Action=(_,_)=>Task.FromResult(new WebReviewResult(WebReviewOutcome.RequiresUserAction));
        public Task<WebReviewResult> ReviewAsync(WebReviewRequest r,CancellationToken t){Calls++;Last=r;return Action(r,t);}
    }
}
