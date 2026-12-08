using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Net.Http;
using Microsoft.Data.Sqlite;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Apple;
using Node.Engine.Verification;
var cases=new List<object>();await Run(false);await Run(true);await Run(false,true);await Run(false,false,0);await Admission(false);await Admission(true);await PauseExpiry();await LastUse(false);await LastUse(true);await Deferred503Stops();await CachedRouteMove();await TerminalBehindRunningCheckpoint();var report=JsonSerializer.Serialize(new{allPassed=true,externalRequests=0,scope="Synthetic verifier; two loopback SOCKS greeting-only servers; no credential verification requests",cases},new JsonSerializerOptions{WriteIndented=true});File.WriteAllText(args[0],report);Console.WriteLine(report);
async Task Run(bool recover,bool singleRoute=false,int retries=2)
{
 await using var a=new Socks();await using var b=new Socks();var root=Path.Combine(Path.GetTempPath(),"v17-503-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);var input=Path.Combine(root,"fixture.txt");File.WriteAllText(input,"fixture----mock\n");var reg=new Registrar();var verifier=new Verifier(recover);using var lab=new DataFileWorkspace(Path.Combine(root,"data"),deviceRegistrar:reg,accountVerifier:verifier);var ready=lab.StartLocal("self",input,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,UseProxyFlow=true,PublicHeadersThroughProxy=true,UseDevicePool=true,DeviceCooldownSeconds=0,DeviceMaxUses=100,PublicHeaderReuse=100,ProxyRetryCount=retries,ProxyTimeoutSeconds=1,ProxyTtlSeconds=60,DeferredTimeoutLimit=0,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=30},singleRoute?[new(){Address=a.Address,ProxyKind=ProxyKind.Socks5}]:[new(){Address=a.Address,ProxyKind=ProxyKind.Socks5},new(){Address=b.Address,ProxyKind=ProxyKind.Socks5}]);var watch=Stopwatch.StartNew();DataFileView view;while((view=lab.Get("self",job.Id)).State=="Running"){if(watch.ElapsedMilliseconds>25000)throw new TimeoutException(view.LatestIssue);await Task.Delay(10);}var row=lab.Page("self",job.Id,"all",1,100).Rows.Single();if(view.RowsCommitted!=1||view.RowsRecovered!=0)throw new Exception("lost/placeholder row");Check(reg.Registered==1&&reg.Rebind==0&&verifier.Devices.Distinct().Count()==1,"503 forced fresh device/header");Check(view.DeferredTimeoutsQueued==0,"503 leaked into fresh-device deferred queue");Check(verifier.Calls==(recover?2:singleRoute?1:retries+1),"503 retry cap");Check(row.Status==(recover?"PasswordCorrect":"Timeout"),"503 wrong category");Check(Verifier.Http503().Recovery==RecoveryAction.ReplaceIp,"503 recovery contract");cases.Add(new{scenario=singleRoute?"503_no_replacement_route_stays_timeout":retries==0?"503_zero_retries":recover?"503_then_success":"503_until_exhausted",calls=verifier.Calls,reg.Registered,reg.Rebind,reg.Move,headerGenerationsFetched=reg.Registered+reg.Rebind,deviceIds=verifier.Devices.Distinct().Count(),routes=verifier.Routes,view.RowsRecovered,view.DeferredTimeoutsQueued,row.Status,row.BusinessCode,row.HttpStatus,row.TimeoutCount,http503Recovery=Verifier.Http503().Recovery.ToString()});
}

void Check(bool ok,string message){if(!ok)throw new Exception(message);}
async Task Until(Func<bool> f,int ms=12000){var watch=Stopwatch.StartNew();while(!f()){if(watch.ElapsedMilliseconds>ms)throw new TimeoutException("fixture condition");await Task.Delay(10);}}
(DataFileWorkspace Lab,DataFileView Job,AppleDeviceContext Context,HeaderProvider Provider,HeaderVerifier Verifier) HeaderLab(int rows,int limit,TimeSpan lifetime,Func<Task>? after=null)
{
 var root=Path.Combine(Path.GetTempPath(),"v17-header-admission-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);var input=Path.Combine(root,"fixture.txt");File.WriteAllLines(input,Enumerable.Range(1,rows).Select(i=>$"fixture{i}----mock"));var store=new AppleDeviceStateStore(Path.Combine(root,"devices"));var identity=store.LoadOrCreate("slot-0");identity.AdiPb="AQID";store.Save("slot-0",identity);var settings=new AppleVerificationSettings{DeviceDirectory=Path.Combine(root,"devices"),AnisetteOrigins=["http://fixture.invalid"],ExtraCaPem=null,HeaderLifetime=lifetime};var provider=new HeaderProvider();var anisette=new AppleAnisetteClient(settings,store,new HttpClient(provider),new HttpClient(provider));var header=new ApplePublicHeaders("old","mdm","1","lu",identity.DeviceId,identity.Profile.ClientInfo,identity.Profile.UserAgent,"en_US","US");var context=new AppleDeviceContext("slot-0",identity.Profile,header,Stopwatch.GetTimestamp(),"",false,limit);var verifier=new HeaderVerifier(new AppleHeadersSource(anisette,settings)){AfterPrepare=after};var lab=new DataFileWorkspace(Path.Combine(root,"data"),deviceRegistrar:new HeaderRegistrar(new RegisteredDevice(identity.DeviceId,DateTimeOffset.UtcNow,context)),accountVerifier:verifier);var ready=lab.StartLocal("self",input,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,UseDevicePool=true,DeviceCooldownSeconds=0,DeviceMaxUses=100,PublicHeaderReuse=limit,ProxyRetryCount=0,ProxyTimeoutSeconds=1,DeferredTimeoutLimit=0,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=1});return(lab,job,context,provider,verifier);
}
async Task Admission(bool stop)
{
 var(lab,job,context,provider,verifier)=HeaderLab(6,5,TimeSpan.FromHours(1));using(lab)
 {
  await Until(()=>provider.Calls>0&&lab.Get("self",job.Id).RowsFinished==5);await Task.Delay(2200);var view=lab.Get("self",job.Id);var head=lab.CaptureSidebandSnapshot(job.Id).OrderedCommit!;Check(!head.HeadClaimed&&head.NextPhysicalRow==6&&view.RowsRecovered==0&&verifier.Calls==5&&context.Uses==5&&view.DeviceUsesStarted==5,"header refresh failure admitted sixth account or consumed quota");
  cases.Add(new{scenario=stop?"stop_during_unclaimed_header_refresh":"quota5_refresh_failure_does_not_claim6",claimedSixth=head.HeadClaimed,view.RowsRecovered,view.DeviceUsesStarted,headerUsesBeforeRefresh=context.Uses,providerAttempts=provider.Calls});
  if(stop)lab.Cancel("self",job.Id);else provider.AllowSuccess=true;
  await Until(()=>lab.Get("self",job.Id).State!="Running");var final=lab.Get("self",job.Id);Check(final.RowsCommitted==(stop?5:6)&&final.Counts["Other"]==0&&final.RowsRecovered==0,"unclaimed preparation manufactured result");Check(context.Uses==(stop?5:1),"preparation consumed header quota instead of actual verification");cases.Add(new{scenario=stop?"stop_preserves_only_claimed5":"refresh_success_then_claim6_once",final.State,final.RowsCommitted,headerUsesAfter=context.Uses,final.RowsRecovered});
 }
}
async Task PauseExpiry()
{
 var prepared=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var once=0;
 var(lab,job,context,provider,verifier)=HeaderLab(1,5,TimeSpan.FromMilliseconds(500),async()=>{if(Interlocked.Increment(ref once)==1){prepared.TrySetResult();await release.Task;}});using(lab)
 {
  try{await prepared.Task.WaitAsync(TimeSpan.FromSeconds(4));lab.Pause("self",job.Id,true);release.TrySetResult();await Task.Delay(850);lab.Pause("self",job.Id,false);await Until(()=>provider.Calls>0);var view=lab.Get("self",job.Id);Check(view.RowsFinished==0&&!lab.CaptureSidebandSnapshot(job.Id).OrderedCommit!.HeadClaimed,"pause-expired header slipped through admission");provider.AllowSuccess=true;await Until(()=>lab.Get("self",job.Id).State!="Running");Check(lab.Get("self",job.Id).Counts["PasswordCorrect"]==1,"resume lost account");cases.Add(new{scenario="pause_expired_generation_rechecked_before_claim",claimedBeforeRefresh=false,finalCorrect=1});}
  finally{release.TrySetResult();provider.AllowSuccess=true;}
 }
}
async Task LastUse(bool recover)
{
 await using var a=new Socks();await using var b=new Socks();var root=Path.Combine(Path.GetTempPath(),"v17-last-use10-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);var input=Path.Combine(root,"fixture.txt");File.WriteAllLines(input,Enumerable.Range(1,11).Select(i=>$"fixture{i}----mock"));var events=new List<string>();var reg=new LastRegistrar(events);var verifier=new LastVerifier(reg,events,recover);using var lab=new DataFileWorkspace(Path.Combine(root,"data"),deviceRegistrar:reg,accountVerifier:verifier);var ready=lab.StartLocal("self",input,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,UseProxyFlow=true,PublicHeadersThroughProxy=true,UseDevicePool=true,DeviceCooldownSeconds=0,DeviceMaxUses=10,PublicHeaderReuse=100,ProxyRetryCount=2,ProxyTimeoutSeconds=1,ProxyTtlSeconds=60,DeferredTimeoutLimit=0,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=30},[new(){Address=a.Address,ProxyKind=ProxyKind.Socks5},new(){Address=b.Address,ProxyKind=ProxyKind.Socks5}]);await Until(()=>lab.Get("self",job.Id).State!="Running");var final=lab.Get("self",job.Id);var rows=lab.Page("self",job.Id,"all",1,100).Rows;Check(final.RowsCommitted==11&&final.DeviceUsesStarted==11&&final.RowsRecovered==0,"logical device uses changed");Check(reg.Registered==2&&reg.Deleted==1&&reg.Rebind==0&&verifier.TenthCalls==3,"device limit10 retry replaced/deleted early");Check(rows.Single(r=>r.LineNumber==10).DeviceUsed==10&&rows.Single(r=>r.LineNumber==11).DeviceUsed==1,"last use count/next device count");Check(events.IndexOf("row10:final")<events.IndexOf("delete:fixture-device-1")&&events.IndexOf("delete:fixture-device-1")<events.IndexOf("register:fixture-device-2")&&events.IndexOf("register:fixture-device-2")<events.IndexOf("row11:start"),"delete/register/admit order");Check(rows.Single(r=>r.LineNumber==10).Status==(recover?"PasswordCorrect":"Timeout"),"last-use503 final category");cases.Add(new{scenario=recover?"device10_last_account_recovers_then_delete":"device10_last_account_timeout_then_delete",reg.Registered,reg.Deleted,reg.Rebind,verifier.TenthCalls,final.DeviceUsesStarted,final.RowsRecovered,events});
}

async Task Deferred503Stops()
{
 var root=Path.Combine(Path.GetTempPath(),"v17-deferred503-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);var input=Path.Combine(root,"fixture.txt");File.WriteAllText(input,"fixture----mock");var verifier=new Deferred503Verifier();var reg=new Registrar();using var lab=new DataFileWorkspace(Path.Combine(root,"data"),deviceRegistrar:reg,accountVerifier:verifier);var ready=lab.StartLocal("self",input,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,UseDevicePool=true,DeviceMaxUses=100,DeviceCooldownSeconds=0,ProxyRetryCount=2,DeferredTimeoutLimit=5,DelayMs=1,ValidateRowFormat=false});await Until(()=>lab.Get("self",job.Id).State!="Running");var final=lab.Get("self",job.Id);var row=lab.Page("self",job.Id,"all",1,100).Rows.Single();Check(verifier.Calls==6&&reg.Registered==4&&final.DeferredTimeoutsQueued==1&&final.DeferredRetriesCompleted==1&&row.Status=="Timeout"&&row.HttpStatus==503&&row.TimeoutCount==5,"second-phase503 did not follow bounded v16 one-use groups");cases.Add(new{scenario="deferred503_one_use_groups_stop_at_accumulated_budget",verifier.Calls,reg.Registered,final.DeferredTimeoutsQueued,final.DeferredRetriesCompleted,row.Status,row.HttpStatus});
}
async Task CachedRouteMove()
{
 var root=Path.Combine(Path.GetTempPath(),"v17-header-route-"+Guid.NewGuid().ToString("N"));var settings=new AppleVerificationSettings{DeviceDirectory=root,AnisetteOrigins=["http://fixture.invalid"],HeaderLifetime=TimeSpan.FromHours(1)};var provider=new HeaderProvider();var client=new AppleAnisetteClient(settings,null,new HttpClient(provider),new HttpClient(provider));var profile=AppleDeviceProfile.Create();var cached=new ApplePublicHeaders("cached","mdm","1","lu","fixture",profile.ClientInfo,profile.UserAgent,"en_US","US");var context=new AppleDeviceContext("slot-0",profile,cached,Stopwatch.GetTimestamp(),"127.0.0.1:1001",true,5);var first=await context.GetAsync(client,settings.HeaderLifetime,default);await context.MoveProxyAsync("127.0.0.1:1002",default);var second=await context.GetAsync(client,settings.HeaderLifetime,default);Check(ReferenceEquals(first,second)&&ReferenceEquals(cached,second)&&context.Uses==2&&provider.Calls==0,"healthy route move forced public header refresh/reset quota");cases.Add(new{scenario="route_move_keeps_actual_cached_header_generation",sameHeaderObject=true,context.Uses,provider.Calls});
}

async Task TerminalBehindRunningCheckpoint()
{
 var root=Path.Combine(Path.GetTempPath(),"v17-terminal-checkpoint-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);var input=Path.Combine(root,"fixture.txt");File.WriteAllLines(input,Enumerable.Range(1,4).Select(i=>$"fixture{i}----mock"));var verifier=new CheckpointVerifier();var data=Path.Combine(root,"data");using var lab=new DataFileWorkspace(data,accountVerifier:verifier);var ready=lab.StartLocal("self",input,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=4,DelayMs=1,ValidateRowFormat=false});await Until(()=>lab.Get("self",job.Id).RowsFinished==3);
 // v30 keeps a single ordered writer: the job.json metadata checkpoint. There is no
 // history SQLite transaction left to hold, so wait on the metadata channel itself and
 // prove the removed history channel is never reported.
 var beforeMetadata=lab.CaptureSidebandSnapshot(job.Id).OrderedCommit?.CheckpointPersistence?.MetadataWrites??0;
 lab.Pause("self",job.Id,true);lab.Pause("self",job.Id,false);
 await Until(()=>{var persistence=lab.CaptureSidebandSnapshot(job.Id).OrderedCommit?.CheckpointPersistence;return persistence is {MetadataWrites:>0}&&persistence.MetadataWrites>beforeMetadata;});
 var checkpoint=lab.CaptureSidebandSnapshot(job.Id).OrderedCommit!.CheckpointPersistence!;Check(!checkpoint.HistoryActive&&checkpoint.HistoryWrites==0&&checkpoint.Phase is "MetadataFile" or "Idle","removed history checkpoint channel still reported");
 verifier.Release.TrySetResult();var path=Path.Combine(data,job.ResultDirectory,"job.json");await Until(()=>{try{using var d=JsonDocument.Parse(File.ReadAllText(path));return d.RootElement.GetProperty("view").GetProperty("state").GetString()=="Completed";}catch(IOException){return false;}catch(JsonException){return false;}});
 cases.Add(new{scenario="terminal_metadata_checkpoint_without_history_channel",terminalMetadataWritten=true,historyChannelRemoved=true,metadataWrites=checkpoint.MetadataWrites,phase=checkpoint.Phase});
 await Until(()=>lab.Get("self",job.Id).State=="Completed");Check(!lab.IsBusy,"gate stayed closed after the terminal metadata save");var final=lab.Get("self",job.Id);Check(final.RowsCommitted==4&&final.RowsRecovered==0&&lab.Page("self",job.Id,"all",1,100).Rows.Count==4,"finalizing preview lost rows");
}
sealed class Bound(string address,int reuse):IProxyBoundDevice{public string ProxyAddress{get;set;}=address;public bool PublicHeadersThroughProxy=>true;public int ReuseLimit=>reuse;}
sealed class Registrar:IDeviceRegistrar
{
 public int Registered,Rebind,Move;
 public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken ct)=>Task.FromResult(new RegisteredDevice("fixture-device-"+Interlocked.Increment(ref Registered),DateTimeOffset.UtcNow,new Bound(r.ProxyAddress,r.PublicHeaderReuse)));
 public Task RetireAsync(RegisteredDevice d,CancellationToken ct)=>Task.CompletedTask;
 public Task RebindProxyAsync(RegisteredDevice d,string address,CancellationToken ct){Interlocked.Increment(ref Rebind);((Bound)d.State!).ProxyAddress=address;return Task.CompletedTask;}
 public Task MoveProxyAsync(RegisteredDevice d,string address,CancellationToken ct){Interlocked.Increment(ref Move);((Bound)d.State!).ProxyAddress=address;return Task.CompletedTask;}
}
sealed class Verifier(bool recover):IAccountVerifier
{
 public int Calls;public List<string> Devices=[],Routes=[];
 public static AccountVerificationResult Http503()=>(AccountVerificationResult)typeof(AppleGsaVerifier).GetMethod("HttpFailure",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[503,null])!;
 public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken ct){var n=Interlocked.Increment(ref Calls);Devices.Add(r.Device!.Id);Routes.Add(r.ProxyAddress);return Task.FromResult(recover&&n>1?new AccountVerificationResult(AccountOutcome.PasswordCorrect):Http503());}
}
sealed class Socks:IAsyncDisposable
{
 private readonly TcpListener listener=new(IPAddress.Loopback,0);private readonly CancellationTokenSource stop=new();private readonly Task server;
 public string Address=>"127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;
 public Socks(){listener.Start();server=Loop();}
 private async Task Loop(){try{while(!stop.IsCancellationRequested){var client=await listener.AcceptTcpClientAsync(stop.Token);_=Serve(client);}}catch(OperationCanceledException){}catch(ObjectDisposedException){}}
 private async Task Serve(TcpClient client){using(client){try{var stream=client.GetStream();var bytes=new byte[3];await stream.ReadExactlyAsync(bytes,stop.Token);await stream.WriteAsync(new byte[]{5,0},stop.Token);await Task.Delay(10,stop.Token);}catch{}}}
 public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await server;stop.Dispose();}
}

sealed class HeaderProvider:HttpMessageHandler
{
 public volatile bool AllowSuccess;public int Calls;
 protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct){Interlocked.Increment(ref Calls);return Task.FromResult(AllowSuccess?new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("{\"result\":\"Headers\",\"X-Apple-I-MD\":\"new\",\"X-Apple-I-MD-M\":\"mdm\",\"X-Apple-I-MD-RINFO\":\"1\"}")}:new HttpResponseMessage(HttpStatusCode.ServiceUnavailable){Content=new StringContent("fixture unavailable")});}
}
sealed class HeaderRegistrar(RegisteredDevice device):IDeviceRegistrar
{
 public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken ct)=>Task.FromResult(device);
 public Task RetireAsync(RegisteredDevice d,CancellationToken ct)=>Task.CompletedTask;
}
sealed class HeaderVerifier(IAppleHeadersSource source):IAccountVerifier,IAccountVerifierPreparation
{
 public int Calls;public Func<Task>? AfterPrepare;
 public async Task PrepareForAccountAsync(RegisteredDevice? device,RequestStageRunner stages,CancellationToken ct){await source.PrepareForAccountAsync(device,stages,ct);if(AfterPrepare is not null)await AfterPrepare();}
 public bool IsReadyForAccount(RegisteredDevice? device)=>source.IsReadyForAccount(device);
 public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken ct){await source.GetAsync(r.Device,r.Stages!,ct);Interlocked.Increment(ref Calls);return new(AccountOutcome.PasswordCorrect);}
}
sealed class LastRegistrar(List<string> events):IDeviceRegistrar
{
 public int Registered,Deleted,Rebind;
 public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken ct){var id="fixture-device-"+(++Registered);events.Add("register:"+id);return Task.FromResult(new RegisteredDevice(id,DateTimeOffset.UtcNow,new Bound(r.ProxyAddress,r.PublicHeaderReuse)));}
 public Task RetireAsync(RegisteredDevice d,CancellationToken ct)=>Task.CompletedTask;
 public Task DeleteAsync(RegisteredDevice d,CancellationToken ct){Deleted++;events.Add("delete:"+d.Id);return Task.CompletedTask;}
 public Task RebindProxyAsync(RegisteredDevice d,string address,CancellationToken ct){Rebind++;((Bound)d.State!).ProxyAddress=address;return Task.CompletedTask;}
 public Task MoveProxyAsync(RegisteredDevice d,string address,CancellationToken ct){((Bound)d.State!).ProxyAddress=address;return Task.CompletedTask;}
}
sealed class LastVerifier(LastRegistrar registrar,List<string> events,bool recover):IAccountVerifier
{
 public int TenthCalls;
 public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken ct)
 {
  if(r.Record.LineNumber==10){var n=++TenthCalls;if(registrar.Deleted!=0||r.Device!.Id!="fixture-device-1")throw new Exception("last-use identity deleted/replaced mid-account");events.Add(n==3?"row10:final":"row10:retry"+n);return Task.FromResult(n<3||!recover?Verifier.Http503():new AccountVerificationResult(AccountOutcome.PasswordCorrect));}
  if(r.Record.LineNumber==11){events.Add("row11:start");if(registrar.Deleted!=1||r.Device!.Id!="fixture-device-2")throw new Exception("next row reused exhausted identity");}
  return Task.FromResult(new AccountVerificationResult(AccountOutcome.PasswordCorrect));
 }
}

sealed class Deferred503Verifier:IAccountVerifier
{
 public int Calls;
 public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken ct){var n=++Calls;return Task.FromResult(n<=3?new AccountVerificationResult(AccountOutcome.Timeout,Evidence:new(200,"APPLE_TRY_AGAIN"),Retryable:true):Verifier.Http503());}
}

sealed class CheckpointVerifier:IAccountVerifier
{
 public TaskCompletionSource Release{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken ct){if(r.Record.LineNumber==1)await Release.Task.WaitAsync(ct);return new(AccountOutcome.PasswordCorrect);}
}
