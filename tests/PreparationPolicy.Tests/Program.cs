using OfflineFixtures;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Apple;
using Node.Engine.Verification;
var cases=new List<object>();var root=Path.Combine(Path.GetTempPath(),"preparation-policy-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
void Check(bool ok,string why){if(!ok)throw new Exception(why);}
async Task Until(Func<bool> done){var w=Stopwatch.StartNew();while(!done()){if(w.Elapsed>TimeSpan.FromSeconds(45))throw new TimeoutException("fixture condition");await Task.Delay(15);}}
string Input(string name,int rows){var p=Path.Combine(root,name+".txt");File.WriteAllLines(p,Enumerable.Range(1,rows).Select(i=>"fixture"+i+"----mock"));return p;}
foreach(var headersThroughProxy in new[]{true,false})
await using(var a=new Socks())await using(var b=new Socks())
{
 var registrar=new PreparingRegistrar();var verifier=new ReadyVerifier(registrar);using var lab=OfflineWorkspace.Create(Path.Combine(root,"preparation-"+headersThroughProxy),deviceRegistrar:registrar,accountVerifier:verifier);
 var ready=lab.StartLocal("self",Input("prepare-"+headersThroughProxy,1),true);var j=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,UseDevicePool=true,UseProxyFlow=true,PublicHeadersThroughProxy=headersThroughProxy,DeviceCooldownSeconds=0,DeviceMaxUses=100,ProxyRetryCount=0,KeepPreparingDevices=false,ProxyTimeoutSeconds=15,ProxyTtlSeconds=60,DelayMs=1,RowDeadlineSeconds=1,ValidateRowFormat=false},[new(){Address=a.Address,ProxyKind=ProxyKind.Socks5},new(){Address=b.Address,ProxyKind=ProxyKind.Socks5}]);
 await registrar.HeadersWaiting.Task.WaitAsync(TimeSpan.FromSeconds(40));var pre=lab.Get("self",j.Id);Check(pre.RowsCommitted==0&&pre.RowsRecovered==0&&pre.DeviceUsesStarted==0&&verifier.Calls==0&&lab.CaptureSidebandSnapshot(j.Id).OrderedCommit?.HeadClaimed==false,"preparation claimed an account before headers");
 registrar.AllowHeaders.TrySetResult();await Until(()=>lab.Get("self",j.Id).State!="Running");var end=lab.Get("self",j.Id);var row=lab.Page("self",j.Id,"all",1,100).Rows.Single();
 Check(end.State=="Completed"&&end.Counts["PasswordCorrect"]==1&&end.RowsRecovered==0&&row.TimeoutCount==0&&end.BusinessTimeouts==0,"preparation spent account retry budget");Check(registrar.IdentityCreated==1&&registrar.RegisterAttempts==3&&registrar.HeaderAttempts==3&&registrar.Budgets.All(x=>x==15)&&registrar.Routes.Distinct().Count()==(headersThroughProxy?2:1)&&(!headersThroughProxy?end.ProxyPoolEvicted==0:true),"registration/header stages or routes incorrect");
 cases.Add(new{test="unlimited_preparation_with_zero_account_retries",headersThroughProxy,registrar.RegisterAttempts,registrar.HeaderAttempts,registrar.IdentityCreated,stageBudgetSeconds=15,accountRetryLimit=0,accountCalls=verifier.Calls,row.TimeoutCount,end.RowsRecovered,preClaimedRows=pre.RowsCommitted,routes=registrar.Routes.Distinct().Count()});
}
{
 var verifier=new DrainingVerifier();using var lab=OfflineWorkspace.Create(Path.Combine(root,"drain"),accountVerifier:verifier);var ready=lab.StartLocal("self",Input("drain",5),true);var j=lab.StartSimulation("self",ready.Id,new(){Concurrency=2,DelayMs=1,ValidateRowFormat=false});await verifier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));lab.Cancel("self",j.Id);await Task.Delay(150);Check(verifier.Calls==2&&lab.Get("self",j.Id).Stopping,"stop admitted another account");verifier.Release.TrySetResult();await Until(()=>lab.Get("self",j.Id).State!="Running");var end=lab.Get("self",j.Id);Check(end.State=="Cancelled"&&end.RowsCommitted==2&&end.Counts["PasswordCorrect"]==2&&end.RowsRecovered==0,"stop did not drain already-claimed business");cases.Add(new{test="stop_drains_business_without_new_claims",verifier.Calls,end.State,end.RowsCommitted,end.RowsRecovered});
}
{
 var registrar=new StickyRegistrar();var verifier=new StickyVerifier();using var lab=OfflineWorkspace.Create(Path.Combine(root,"sticky"),deviceRegistrar:registrar,accountVerifier:verifier);
 var ready=lab.StartLocal("self",Input("sticky",10),true);var j=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,UseDevicePool=true,DeviceCooldownSeconds=0,DeviceMaxUses=5,DelayMs=1,ValidateRowFormat=false});await verifier.ThirdEntered.Task.WaitAsync(TimeSpan.FromSeconds(6));var mid=lab.Get("self",j.Id);
 Check(mid.DevicesReused==0&&mid.DeviceIdle==0&&registrar.Registered==1&&verifier.Ids.Distinct().Count()==1,"worker returned/reborrowed device between accounts");lab.Cancel("self",j.Id);verifier.Release.TrySetResult();await Until(()=>lab.Get("self",j.Id).State!="Running");var end=lab.Get("self",j.Id);Check(end.RowsCommitted==3&&end.DeviceIdle==1&&end.DeviceLeased==0&&registrar.Deleted==0,"live device not returned after stop drain");
 var nextReady=lab.StartLocal("self",Input("sticky-next",2),true);var next=lab.StartSimulation("self",nextReady.Id,new(){Concurrency=1,UseDevicePool=true,DeviceCooldownSeconds=0,DeviceMaxUses=5,DelayMs=1,ValidateRowFormat=false});await Until(()=>lab.Get("self",next.Id).State!="Running");var rows=lab.Page("self",next.Id,"all",1,100).Rows;var final=lab.Get("self",next.Id);Check(rows.Select(r=>r.DeviceUsed).SequenceEqual(new[]{4,5})&&registrar.Registered==1&&registrar.Deleted==1&&final.DeviceIdle==0&&final.DevicesReused==1,"stop lost lifetime or exhausted device returned to idle");
 cases.Add(new{test="sticky_worker_device_returned_only_after_stop_then_reused_to_limit",heldAcrossThreeAccounts=true,end.RowsCommitted,end.DeviceIdle,usedNextTask=rows.Select(r=>r.DeviceUsed).ToArray(),registrar.Registered,registrar.Deleted});
}
await using(var server=new HttpFixture(503))
{
 var dir=Path.Combine(root,"device");var store=new AppleDeviceStateStore(dir);var identity=store.LoadOrCreate("slot-0");identity.AdiPb="AQID";store.Save("slot-0",identity);var settings=new AppleVerificationSettings{DeviceDirectory=dir,AnisetteOrigins=["http://fixture.invalid"],GsaEndpoint=server.Endpoint,ExtraCaPem=null,HeaderLifetime=TimeSpan.FromMinutes(5)};var provider=new Provider();var anisette=new AppleAnisetteClient(settings,store,new HttpClient(provider),new HttpClient(provider));var old=new ApplePublicHeaders("old","mdm","1","lu",identity.DeviceId,identity.Profile.ClientInfo,identity.Profile.UserAgent,"en_US","US");var context=new AppleDeviceContext("slot-0",identity.Profile,old,Stopwatch.GetTimestamp(),"",false,5);var device=new RegisteredDevice(identity.DeviceId,DateTimeOffset.UtcNow,context);var verifier=new AppleGsaVerifier(settings,new AppleHeadersSource(anisette,settings));await using var session=verifier.CreateSession();var preparation=(IAccountVerifierPreparation)session;var stages=new RequestStageRunner(TimeSpan.FromSeconds(15));var input=Input("quota",6);
 AccountVerificationRequest Request(int row)=>new(new(input,row,(row-1)*17,16),device,"",1,1,100,stages){PreparedAdmission=true};
 for(var i=1;i<=5;i++){await preparation.PrepareForAccountAsync(device,stages,default);Check(preparation.IsReadyForAccount(device),"not ready before claim");var r=await session.VerifyAsync(Request(i),default);Check(r.Evidence?.HttpStatus==503,"fixture not HTTP503");}
 for(var retry=0;retry<3;retry++){var r=await session.VerifyAsync(Request(5),default);Check(r.Evidence?.HttpStatus==503,"last account lost its headers");}
 Check(context.Uses==5&&provider.Calls==0&&server.Bodies.Count==8&&server.Bodies.All(x=>x.Contains(">old<")),"quota5 retry refreshed/incremented public headers");cases.Add(new{test="fifth_account_retries_reuse_same_headers_past_quota",logicalHeaderUses=context.Uses,publicHeaderFetches=provider.Calls,httpRequests=server.Bodies.Count,sameDevice=true});
 bool blocked=false;try{await preparation.PrepareForAccountAsync(device,stages,default);}catch(InvalidOperationException){blocked=true;}Check(blocked&&context.Uses==5,"sixth account did not wait for header refresh");provider.Allow=true;await preparation.PrepareForAccountAsync(device,stages,default);await session.VerifyAsync(Request(6),default);Check(context.Uses==1&&provider.Calls==2&&server.Bodies.Last().Contains(">new<"),"next account failed to use a fresh generation");cases.Add(new{test="refresh_before_sixth_account_not_during_fifth",blockedBeforeNextClaim=blocked,context.Uses,provider.Calls});
 // A TTL boundary after admission must not invalidate the already-admitted snapshot.
 var ttlSettings=new AppleVerificationSettings{DeviceDirectory=dir,AnisetteOrigins=["http://fixture.invalid"],GsaEndpoint=server.Endpoint,ExtraCaPem=null,HeaderLifetime=TimeSpan.FromSeconds(1)};var ttlProvider=new Provider();var ttlClient=new AppleAnisetteClient(ttlSettings,store,new HttpClient(ttlProvider),new HttpClient(ttlProvider));var ttlContext=new AppleDeviceContext("slot-0",identity.Profile,old,Stopwatch.GetTimestamp(),"",false,5);var ttlDevice=new RegisteredDevice(identity.DeviceId,DateTimeOffset.UtcNow,ttlContext);await using var ttlSession=new AppleGsaVerifier(ttlSettings,new AppleHeadersSource(ttlClient,ttlSettings)).CreateSession();var ttlPrep=(IAccountVerifierPreparation)ttlSession;await ttlPrep.PrepareForAccountAsync(ttlDevice,stages,default);await Task.Delay(1100);var admitted=new AccountVerificationRequest(new(input,1,0,16),ttlDevice,"",1,1,100,stages){PreparedAdmission=true};await ttlSession.VerifyAsync(admitted,default);await ttlSession.VerifyAsync(admitted,default);Check(ttlProvider.Calls==0&&ttlContext.Uses==1,"TTL crossing refreshed already-claimed account");cases.Add(new{test="admission_snapshot_survives_header_ttl_during_current_account",ttlContext.Uses,headerFetches=ttlProvider.Calls});
 var guardCalls=0;var countBefore=server.Bodies.Count;var noSend=await session.VerifyAsync(Request(6) with{RouteIsValid=()=>{guardCalls++;return false;}},default);Check(noSend.Evidence?.BusinessCode=="PROXY_LEASE_EXPIRED"&&server.Bodies.Count==countBefore&&guardCalls==1,"expired route sent HTTP");cases.Add(new{test="hard_expiry_guard_blocks_http_send",guardCalls,additionalHttpRequests=server.Bodies.Count-countBefore,noSend.Evidence!.BusinessCode});
}
{
 var source=new InflightHeaders();var settings=new AppleVerificationSettings{DeviceDirectory=root,AnisetteOrigins=["http://127.0.0.1:1"],GsaEndpoint=new Uri("http://127.0.0.1:1"),ExtraCaPem=null};var actual=new AppleGsaVerifier(settings,source);var data=Path.Combine(root,"legacy-stop");string jobId;
 using(var lab=OfflineWorkspace.Create(data,accountVerifier:new LegacyFactory(actual)))
 {
  var ready=lab.StartLocal("self",Input("legacy",2),true);var j=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1,ValidateRowFormat=false,ProxyTimeoutSeconds=15,ProxyRetryCount=0});jobId=j.Id;await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));lab.Cancel("self",j.Id);await Task.Delay(100);Check(lab.Get("self",j.Id).State=="Running"&&source.Calls==1,"stop interrupted in-flight compatibility preparation");source.Finish.TrySetException(new IOException("offline fixture"));await Until(()=>lab.Get("self",j.Id).State!="Running");var end=lab.Get("self",j.Id);var row=lab.Page("self",j.Id,"all",1,100).Rows.Single();Check(end.State=="Cancelled"&&row.Status=="Skipped"&&row.BusinessCode=="USER_STOPPED_UNVERIFIED"&&row.TimeoutCount==0&&end.Counts["Other"]==0&&end.RowsRecovered==0&&source.Calls==1,"compatibility stop fabricated account conclusion");
 }
 using var reopened=OfflineWorkspace.Create(data);var saved=reopened.Page("self",jobId,"all",1,100).Rows.Single();Check(saved.BusinessCode=="USER_STOPPED_UNVERIFIED"&&saved.Reason.Contains("未完成"),"stop reason not persisted");cases.Add(new{test="stop_waits_current_preparation_but_never_starts_next_retry",source.Calls,saved.Status,saved.BusinessCode,saved.Reason,saved.TimeoutCount});
}
Console.WriteLine(JsonSerializer.Serialize(new{allPassed=true,externalRequests=0,cases},new JsonSerializerOptions{WriteIndented=true}));
sealed class Bound(string address):IProxyBoundDevice{public string ProxyAddress{get;set;}=address;public bool PublicHeadersThroughProxy=>true;public int ReuseLimit=>100;}
sealed class PreparingRegistrar:IDeviceRegistrar
{
 public int RegisterAttempts,HeaderAttempts,IdentityCreated;public bool Provisioned,HeadersReady;public List<double> Budgets=[];public List<string> Routes=[];public TaskCompletionSource HeadersWaiting=new(TaskCreationOptions.RunContinuationsAsynchronously),AllowHeaders=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public async Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken ct)
 {
  var route=r.FreshProxy is null?r.ProxyAddress:await r.FreshProxy(ct);Routes.Add(route);Budgets.Add(r.Stages!.Timeout.TotalSeconds);
  if(!Provisioned){if(++RegisterAttempts<=2)throw new RequestStageTimeoutException("设备注册/lookup",r.Stages.Timeout,new TimeoutException("fixture"));Provisioned=true;IdentityCreated++;}
  if(++HeaderAttempts<=2)throw new RequestStageTimeoutException("公共头/get_headers",r.Stages.Timeout,new TimeoutException("fixture"));HeadersWaiting.TrySetResult();await r.Stages.RunAsync("公共头/get_headers",t=>AllowHeaders.Task.WaitAsync(t),ct);HeadersReady=true;return new("fixture-device",DateTimeOffset.UtcNow,new Bound(route));
 }
 public Task RetireAsync(RegisteredDevice d,CancellationToken ct)=>Task.CompletedTask;
 public Task MoveProxyAsync(RegisteredDevice d,string route,CancellationToken ct){((Bound)d.State!).ProxyAddress=route;return Task.CompletedTask;}
}
sealed class ReadyVerifier(PreparingRegistrar r):IAccountVerifier{public int Calls;public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest req,CancellationToken ct){if(!r.HeadersReady)throw new Exception("claimed early");Calls++;return Task.FromResult(new AccountVerificationResult(AccountOutcome.PasswordCorrect));}}
sealed class DrainingVerifier:IAccountVerifier{public int Calls;public TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken ct){if(Interlocked.Increment(ref Calls)==2)Entered.TrySetResult();await Release.Task.WaitAsync(ct);return new(AccountOutcome.PasswordCorrect);}}
sealed class Provider:HttpMessageHandler{public int Calls;public bool Allow;protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct){Calls++;return Task.FromResult(Allow?new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("{\"result\":\"Headers\",\"X-Apple-I-MD\":\"new\",\"X-Apple-I-MD-M\":\"mdm\",\"X-Apple-I-MD-RINFO\":\"1\"}")}:new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));}}
sealed class InflightHeaders:IAppleHeadersSource{public int Calls;public TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously);public TaskCompletionSource<ApplePublicHeaders> Finish=new(TaskCreationOptions.RunContinuationsAsynchronously);public Task<ApplePublicHeaders> GetAsync(RegisteredDevice? d,CancellationToken ct){Calls++;Started.TrySetResult();return Finish.Task.WaitAsync(ct);}}
sealed class LegacyFactory(AppleGsaVerifier actual):IAccountVerifier,IAccountVerifierSessionFactory{public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken t)=>actual.VerifyAsync(r,t);public IAccountVerifierSession CreateSession()=>new Forward(actual.CreateSession());sealed class Forward(IAccountVerifierSession s):IAccountVerifierSession{public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken t)=>s.VerifyAsync(r,t);public ValueTask DisposeAsync()=>s.DisposeAsync();}}
sealed class Socks:IAsyncDisposable{readonly TcpListener listener=new(IPAddress.Loopback,0);readonly CancellationTokenSource stop=new();readonly Task loop;public string Address=>"127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;public Socks(){listener.Start();loop=Loop();}async Task Loop(){try{while(!stop.IsCancellationRequested){var c=await listener.AcceptTcpClientAsync(stop.Token);_=Serve(c);}}catch(OperationCanceledException){}catch(ObjectDisposedException){}}async Task Serve(TcpClient c){using(c)try{var stream=c.GetStream();var bytes=new byte[3];await stream.ReadExactlyAsync(bytes,stop.Token);await stream.WriteAsync(new byte[]{5,0},stop.Token);}catch{}}public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await loop;stop.Dispose();}}

sealed class HttpFixture:IAsyncDisposable
{
 readonly TcpListener listener=new(IPAddress.Loopback,0);readonly CancellationTokenSource stop=new();readonly Task loop;readonly int status;
 public List<string> Bodies{get;}=[];public Uri Endpoint{get;}
 public HttpFixture(int status){this.status=status;listener.Start();Endpoint=new("http://127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port+"/");loop=Loop();}
 async Task Loop(){try{while(!stop.IsCancellationRequested){var c=await listener.AcceptTcpClientAsync(stop.Token);_=Serve(c);}}catch(OperationCanceledException){}catch(ObjectDisposedException){}}
 async Task Serve(TcpClient c)
 {
  using(c)try
  {
   var s=c.GetStream();var header=new List<byte>();var one=new byte[1];
   while(true){await s.ReadExactlyAsync(one,stop.Token);header.Add(one[0]);if(header.Count>=4&&Encoding.ASCII.GetString(header.TakeLast(4).ToArray())=="\r\n\r\n")break;}
   var text=Encoding.ASCII.GetString(header.ToArray());var len=int.Parse(text.Split("\r\n").Single(x=>x.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim());var bytes=new byte[len];await s.ReadExactlyAsync(bytes,stop.Token);lock(Bodies)Bodies.Add(Encoding.UTF8.GetString(bytes));
   var body=status==503?"fixture unavailable":"<?xml version=\"1.0\"?><plist version=\"1.0\"><dict><key>Response</key><dict><key>Status</key><dict><key>ec</key><integer>-20101</integer></dict></dict></dict></plist>";
   var payload=Encoding.UTF8.GetBytes(body);await s.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Fixture\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n"),stop.Token);await s.WriteAsync(payload,stop.Token);
  }catch(Exception e)when(e is IOException or OperationCanceledException){}
 }
 public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await loop;stop.Dispose();}
}

sealed class StickyRegistrar:IDeviceRegistrar
{
 public int Registered,Deleted;
 public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken ct)=>Task.FromResult(new RegisteredDevice("sticky-device-"+(++Registered),DateTimeOffset.UtcNow));
 public Task RetireAsync(RegisteredDevice d,CancellationToken ct)=>Task.CompletedTask;
 public Task DeleteAsync(RegisteredDevice d,CancellationToken ct){Deleted++;return Task.CompletedTask;}
}
sealed class StickyVerifier:IAccountVerifier
{
 public int Calls;public List<string> Ids=[];public TaskCompletionSource ThirdEntered=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken ct){Ids.Add(r.Device!.Id);if(++Calls==3){ThirdEntered.TrySetResult();await Release.Task.WaitAsync(ct);}return new(AccountOutcome.PasswordCorrect);}
}
