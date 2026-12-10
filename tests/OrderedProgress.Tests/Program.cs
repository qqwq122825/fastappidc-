using OfflineFixtures;
using System.Diagnostics;
using System.Text.Json;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
var cases=new List<object>();await RetryStillAlive();await GenuinelyInactive();var report=JsonSerializer.Serialize(new{allPassed=true,externalRequests=0,cases},new JsonSerializerOptions{WriteIndented=true});if(args.Length>0)File.WriteAllText(args[0],report);Console.WriteLine(report);
(DataFileWorkspace Lab,DataFileView Job,RetryingVerifier Verifier) NewLab(bool active)
{
 var dir=Path.Combine(Path.GetTempPath(),"ordered-progress-v16-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var input=Path.Combine(dir,"fixture.txt");File.WriteAllLines(input,Enumerable.Range(1,3).Select(i=>$"fixture{i}----mock"));var verifier=new RetryingVerifier{ActiveRetries=active};var lab=OfflineWorkspace.Create(Path.Combine(dir,"data"),deviceRegistrar:new ReadyRegistrar(),accountVerifier:verifier);var ready=lab.StartLocal("self",input,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=3,UseDevicePool=true,DeviceMaxUses=100,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=1,ProxyTimeoutSeconds=1});return(lab,job,verifier);
}
async Task RetryStillAlive()
{
 var(lab,job,verifier)=NewLab(true);using(lab)
 {
  try{await Until(()=>verifier.Attempts>=1);await Task.Delay(2400);var view=lab.Get("self",job.Id);var head=lab.CaptureSidebandSnapshot(job.Id).OrderedCommit!;Check(view.RowsRecovered==0&&view.RowsCommitted==0,"active retry was replaced");Check(head.HeadClaimAgeMs>1000&&head.HeadInactiveMs<500&&head.RowDeadlineKind=="NoProgress","row age/inactivity semantics");cases.Add(new{check="active_retry_not_expired_by_absolute_age",head.HeadClaimAgeMs,head.HeadInactiveMs,view.RowsRecovered});}
  finally{verifier.Release=true;}
  await Until(()=>lab.Get("self",job.Id).State!="Running");var final=lab.Get("self",job.Id);Check(final.Counts["PasswordCorrect"]==3&&final.Counts["Other"]==0&&final.RowsRecovered==0,"late success lost while retrying");cases.Add(new{check="real_results_preserved_after_active_retry",correct=3,other=0,recovered=0});
 }
}
async Task GenuinelyInactive()
{
 var(lab,job,verifier)=NewLab(false);using(lab)
 {
  try{await Until(()=>lab.Get("self",job.Id).RowsRecovered==1);var view=lab.Get("self",job.Id);Check(!verifier.CompletedFirst&&view.RowsCommitted==3,"genuine inactivity watchdog disabled");cases.Add(new{check="no_progress_still_recovers_ordered_head",view.RowsRecovered,view.RowsCommitted});}
  finally{verifier.Release=true;}
  await Until(()=>lab.Get("self",job.Id).State!="Running");var final=lab.Get("self",job.Id);var row=lab.Page("self",job.Id,"all",1,100).Rows.Single(r=>r.LineNumber==1);Check(final.Counts["PasswordCorrect"]==2&&final.Counts["Other"]==1&&row.BusinessCode=="ROW_NOT_RETURNED","unchanged no-conclusion policy");cases.Add(new{check="inactive_placeholder_remains_explicit_not_password_verdict",row.Status,row.BusinessCode,policy="late result after genuine inactivity recovery is unchanged"});
 }
}
void Check(bool value,string message){if(!value)throw new Exception(message);}
async Task Until(Func<bool> f){var watch=Stopwatch.StartNew();while(!f()){if(watch.ElapsedMilliseconds>8000)throw new TimeoutException("fixture condition");await Task.Delay(10);}}
sealed class RetryingVerifier:IAccountVerifier
{
 public volatile bool Release,CompletedFirst,DevicePresent;public bool ActiveRetries=true;public int Attempts;
 public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
 {
  if(request.Record.LineNumber!=1)return new(AccountOutcome.PasswordCorrect);
  DevicePresent=request.Device is not null;if(!DevicePresent)throw new Exception("device not ready before verification");
  while(!Release)
  {
   if(!ActiveRetries){await Task.Delay(25,token);continue;}
   try{await request.Stages!.RunAsync("公共头/get_headers",async ct=>{await Task.Delay(100,ct);throw new IOException("controlled retry only");},token);}
   catch(IOException){Interlocked.Increment(ref Attempts);}
  }
  CompletedFirst=true;return new(AccountOutcome.PasswordCorrect);
 }
}

sealed class ReadyRegistrar:IDeviceRegistrar
{
 public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)=>Task.FromResult(new RegisteredDevice("fixture-device-"+request.WorkerSlot,DateTimeOffset.UtcNow));
 public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
}
