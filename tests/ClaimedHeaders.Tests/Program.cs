using OfflineFixtures;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Node.Engine;
using Node.Engine.Apple;
using Node.Engine.Verification;

var results=new List<object>();var passed=true;
void Check(string name,bool ok,object facts){results.Add(new{name,passed=ok,facts});passed&=ok;}
var root=Path.Combine(Path.GetTempPath(),"sticky503-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
var input=Path.Combine(root,"input.txt");File.WriteAllText(input,"fixture1----mock\nfixture2----mock\n");
var records=new[]{new AccountRecord(input,1,0,16),new AccountRecord(input,2,17,16)};
await using(var server=new HttpFixture(503))
await using(var a=new SocksFixture())
await using(var b=new SocksFixture())
{
 var dir=Path.Combine(root,"devices");var store=new AppleDeviceStateStore(dir);var identity=store.LoadOrCreate("slot-0");identity.AdiPb="AQID";store.Save("slot-0",identity);
 var settings=new AppleVerificationSettings{DeviceDirectory=dir,AnisetteOrigins=["http://fixture.invalid"],GsaEndpoint=server.Endpoint,ExtraCaPem=null,HeaderLifetime=TimeSpan.FromHours(1)};
 var provider=new HeaderProvider();var client=new AppleAnisetteClient(settings,store,new HttpClient(provider),new HttpClient(provider));
 var old=new ApplePublicHeaders("old","mdm","1","lu",identity.DeviceId,identity.Profile.ClientInfo,identity.Profile.UserAgent,"en_US","US");
 var context=new AppleDeviceContext("slot-0",identity.Profile,old,Stopwatch.GetTimestamp(),a.Address,false,1);
 var device=new RegisteredDevice(identity.DeviceId,DateTimeOffset.UtcNow,context);var source=new AppleHeadersSource(client,settings);var verifier=new AppleGsaVerifier(settings,source);
 await using var session=verifier.CreateSession();using var budget=new CancellationTokenSource(TimeSpan.FromSeconds(12));var stages=new RequestStageRunner(TimeSpan.FromSeconds(2));
 var request=new AccountVerificationRequest(records[0],device,a.Address,1,1,100,stages);
 var first=await session.VerifyAsync(request,budget.Token);
 await context.MoveProxyAsync(b.Address,budget.Token);
 var second=await session.VerifyAsync(request with{ProxyAddress=b.Address},budget.Token);
 Check("503_retry_at_header_limit_keeps_same_generation_and_only_changes_route",
  first.Evidence?.HttpStatus==503&&second.Evidence?.HttpStatus==503&&provider.Calls==0&&context.Uses==1&&a.Connections>0&&b.Connections>0&&server.Bodies.Count==2&&server.Bodies.All(x=>x.Contains(">old<")),
  new{first=first.Evidence?.HttpStatus,second=second.Evidence?.HttpStatus,secondCode=second.Evidence?.BusinessCode,providerCalls=provider.Calls,headerUses=context.Uses,routeA=a.Connections,routeB=b.Connections,requests=server.Bodies.Count,deviceIdUnchanged=device.Id==identity.DeviceId});
 provider.AllowSuccess=true;
 await source.PrepareForAccountAsync(device,stages,budget.Token);
 var third=await session.VerifyAsync(request with{Record=records[1],ProxyAddress=b.Address},budget.Token);
 Check("next_account_still_refreshes_exhausted_headers",third.Evidence?.HttpStatus==503&&provider.Calls>0&&context.Uses==1&&server.Bodies.Last().Contains(">new<"),new{third=third.Evidence?.HttpStatus,providerCalls=provider.Calls,headerUses=context.Uses});
}
await using(var server=new HttpFixture(200))
{
 var source=new FlakyHeaders(2);var settings=new AppleVerificationSettings{DeviceDirectory=root,AnisetteOrigins=["http://fixture.invalid"],GsaEndpoint=server.Endpoint,ExtraCaPem=null};
 using var workspace=OfflineWorkspace.Create(Path.Combine(root,"workspace"),accountVerifier:new AppleGsaVerifier(settings,source));
 var single=Path.Combine(root,"single.txt");File.WriteAllText(single,"fixture----mock");
 var ready=workspace.StartLocal("self",single,true);
 var job=workspace.StartSimulation("self",ready.Id,new(){Concurrency=1,ProxyRetryCount=0,ProxyTimeoutSeconds=1,DeferredTimeoutLimit=0,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=1});
 var watch=Stopwatch.StartNew();while(workspace.Get("self",job.Id).State=="Running"){if(watch.Elapsed>TimeSpan.FromSeconds(15))throw new TimeoutException("fixture never completed");await Task.Delay(20);}
 var final=workspace.Get("self",job.Id);var row=workspace.Page("self",job.Id,"all",1,100).Rows.Single();
 Check("post_claim_header_failures_do_not_spend_zero_account_retry_budget_or_make_timeout",
  source.Calls==3&&row.Status!="Timeout"&&row.TimeoutCount==0&&server.Bodies.Count==1&&final.RowsCommitted==1&&final.RowsRecovered==0,
  new{source.Calls,row.Status,row.TimeoutCount,final.State,final.RowsCommitted,final.RowsRecovered,accountRequests=server.Bodies.Count});
}
{
 var source=new FlakyHeaders(int.MaxValue);var settings=new AppleVerificationSettings{DeviceDirectory=root,AnisetteOrigins=["http://fixture.invalid"],GsaEndpoint=new Uri("http://127.0.0.1:1/"),ExtraCaPem=null};
 var verifier=new AppleGsaVerifier(settings,source);await using var session=verifier.CreateSession();using var cancel=new CancellationTokenSource(250);var cancelled=false;string? error=null;AccountVerificationResult? result=null;
 try{result=await session.VerifyAsync(new(records[0],null,"",1,1,100,new RequestStageRunner(TimeSpan.FromSeconds(1))),cancel.Token);}catch(OperationCanceledException)when(cancel.IsCancellationRequested){cancelled=true;}catch(Exception e){error=e.GetType().Name;}
 Check("persistent_header_failure_waits_until_cancellation_without_account_result",cancelled&&result is null,new{cancelled,returnedAccountResult=result is not null,error,source.Calls});
}

foreach(var http503 in new[]{false,true})
await using(var route=new SocksFixture())
await using(var spare=new SocksFixture())
await using(var third=new SocksFixture())
{
 var path=Path.Combine(root,"proxy-faults-"+http503+".txt");File.WriteAllLines(path,Enumerable.Range(1,3).Select(i=>$"fixture{i}----mock"));
 var verifier=new ProxyFaultVerifier(http503);using var workspace=OfflineWorkspace.Create(Path.Combine(root,"proxy-workspace-"+http503),deviceRegistrar:new FixedRegistrar(),accountVerifier:verifier);
 var ready=workspace.StartLocal("self",path,true);var job=workspace.StartSimulation("self",ready.Id,new(){Concurrency=1,UseDevicePool=true,DeviceMaxUses=100,DeviceCooldownSeconds=0,UseProxyFlow=true,PublicHeadersThroughProxy=true,ProxyRetryCount=0,ProxyTimeoutSeconds=1,ProxyTtlSeconds=60,DeferredTimeoutLimit=0,DelayMs=1,ValidateRowFormat=false},[new(){Address=route.Address,ProxyKind=Node.Contracts.ProxyKind.Socks5},new(){Address=spare.Address,ProxyKind=Node.Contracts.ProxyKind.Socks5},new(){Address=third.Address,ProxyKind=Node.Contracts.ProxyKind.Socks5}]);
 var watch=Stopwatch.StartNew();while(workspace.Get("self",job.Id).State=="Running"){if(watch.Elapsed>TimeSpan.FromSeconds(12))throw new TimeoutException("proxy scoring");await Task.Delay(20);}
 var final=workspace.Get("self",job.Id);
 Check(http503?"business_503_does_not_retire_proxy":"init_proxy_tunnel_failures_retire_each_entry_immediately",final.RowsCommitted==3&&final.ProxyPoolEvicted==(http503?0:3)&&verifier.Devices.Distinct().Count()==1&&verifier.Routes.Distinct().Count()==3,new{final.RowsCommitted,final.ProxyPoolEvicted,final.DeviceUsesStarted,deviceIds=verifier.Devices.Distinct().Count()});
}

await using(var a=new SocksFixture())
await using(var b=new SocksFixture())
{
 var path=Path.Combine(root,"preparation.txt");File.WriteAllText(path,"fixture----mock");
 var verifier=new PrepareFaultVerifier();using var workspace=OfflineWorkspace.Create(Path.Combine(root,"prepare-workspace"),deviceRegistrar:new FixedRegistrar(),accountVerifier:verifier);
 var ready=workspace.StartLocal("self",path,true);
 var job=workspace.StartSimulation("self",ready.Id,new(){Concurrency=1,UseDevicePool=true,DeviceMaxUses=100,DeviceCooldownSeconds=0,UseProxyFlow=true,PublicHeadersThroughProxy=true,ProxyRetryCount=0,ProxyTimeoutSeconds=1,ProxyTtlSeconds=60,DeferredTimeoutLimit=0,DelayMs=1,ValidateRowFormat=false},[new(){Address=a.Address,ProxyKind=Node.Contracts.ProxyKind.Socks5},new(){Address=b.Address,ProxyKind=Node.Contracts.ProxyKind.Socks5}]);
 var claimedDuringPreparation=false;var watch=Stopwatch.StartNew();
 while(workspace.Get("self",job.Id).State=="Running")
 {
  if(watch.Elapsed>TimeSpan.FromSeconds(35))throw new TimeoutException("preparation scoring");
  if(verifier.PrepareCalls<=5&&workspace.CaptureSidebandSnapshot(job.Id).OrderedCommit?.HeadClaimed==true)claimedDuringPreparation=true;
  await Task.Delay(10);
 }
 var final=workspace.Get("self",job.Id);
 Check("unclaimed_header_failure_rotates_scores_and_retires_without_account_results",
  verifier.PrepareCalls==6&&verifier.VerifyCalls==1&&final.RowsCommitted==1&&final.RowsRecovered==0&&final.ProxyPoolEvicted==1&&!claimedDuringPreparation,
  new{verifier.PrepareCalls,verifier.VerifyCalls,final.RowsCommitted,final.RowsRecovered,final.ProxyPoolEvicted,claimedDuringPreparation});
}

{
 var clock=new TestClock();var pool=new ExpiringProxyPool(1,60,clock);pool.Merge([new("192.0.2.1:1001",1)],pool.Timestamp);
 using var a=await pool.AcquireAsync();using var b=await pool.AcquireAsync();
 clock.Advance(49);var freshAt49=CanStart(a);
 clock.Advance(1);var denied=false;try{using var extra=await pool.AcquireAsync(default,false);}catch(IOException){denied=true;}
 Check("ttl60_soft50_blocks_new_leases_and_new_accounts_but_keeps_claimed_leases",freshAt49&&!CanStart(a)&&denied&&a.Valid&&b.Valid&&pool.Snapshot().Usable==0&&pool.NeedsRefill,new{freshAt49,at50CanStart=CanStart(a),newLeaseDenied=denied,claimedLeaseAValid=a.Valid,claimedLeaseBValid=b.Valid,pool.Snapshot().Usable,pool.RefillDemand});
 clock.Advance(10);var snapshot=pool.Snapshot();
 Check("ttl60_hard_expiry_removes_pool_entry_even_with_two_outstanding_leases",snapshot.Expired==1&&snapshot.Available==0&&!a.Valid&&!b.Valid,new{snapshot.Expired,snapshot.Available,leaseAValid=a.Valid,leaseBValid=b.Valid});
}
{
 var clock=new TestClock();var pool=new ExpiringProxyPool(1,60,clock);pool.Merge([new("192.0.2.1:1001",1)],pool.Timestamp);using var held=await pool.AcquireAsync();
 pool.ReportPreparationFailure(held);pool.ReportPreparationFailure(held);pool.ReportPreparationFailure(held);
 Check("retirement_blocks_next_account_on_held_lease_without_cancelling_claimed_work",held.Valid&&!CanStart(held)&&pool.Snapshot().Evicted==1,new{claimedLeaseValid=held.Valid,nextAccountAllowed=CanStart(held),pool.Snapshot().Evicted});
}
Console.WriteLine(JsonSerializer.Serialize(new{allChecksPassed=passed,externalRequests=0,cases=results},new JsonSerializerOptions{WriteIndented=true}));
return passed?0:1;

static bool CanStart(ExpiringProxyPool.Lease lease)=>(bool?)(typeof(ExpiringProxyPool.Lease).GetProperty("CanStartAccount")?.GetValue(lease))??lease.Valid;

sealed class TestClock:TimeProvider
{
 long ticks;public override long TimestampFrequency=>1000;public override long GetTimestamp()=>ticks;
 public void Advance(int seconds)=>ticks+=seconds*1000L;
}
sealed class FlakyHeaders(int failures):IAppleHeadersSource
{
 public int Calls;
 public Task<ApplePublicHeaders> GetAsync(RegisteredDevice? d,CancellationToken token)
 {
  token.ThrowIfCancellationRequested();
  if(Interlocked.Increment(ref Calls)<=failures)throw new RequestStageTimeoutException("公共头/get_headers",TimeSpan.FromSeconds(1),new TimeoutException("fixture"));
  var profile=AppleDeviceProfile.Create();return Task.FromResult(new ApplePublicHeaders("ready","mdm","1","lu","fixture",profile.ClientInfo,profile.UserAgent,"en_US","US"));
 }
}
sealed class HeaderProvider:HttpMessageHandler
{
 public int Calls;public bool AllowSuccess;
 protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct)
 {Interlocked.Increment(ref Calls);return Task.FromResult(AllowSuccess?new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent("{\"result\":\"Headers\",\"X-Apple-I-MD\":\"new\",\"X-Apple-I-MD-M\":\"mdm\",\"X-Apple-I-MD-RINFO\":\"1\"}")}:new HttpResponseMessage(HttpStatusCode.ServiceUnavailable){Content=new StringContent("fixture unavailable")});}
}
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
sealed class SocksFixture:IAsyncDisposable
{
 readonly TcpListener listener=new(IPAddress.Loopback,0);readonly CancellationTokenSource stop=new();readonly Task loop;public int Connections;public string Address=>"127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;
 public SocksFixture(){listener.Start();loop=Loop();}
 async Task Loop(){try{while(!stop.IsCancellationRequested){var c=await listener.AcceptTcpClientAsync(stop.Token);_=Serve(c);}}catch(OperationCanceledException){}catch(ObjectDisposedException){}}
 async Task Serve(TcpClient c)
 {
  using(c)try
  {
   var s=c.GetStream();var hello=new byte[2];await s.ReadExactlyAsync(hello,stop.Token);var methods=new byte[hello[1]];await s.ReadExactlyAsync(methods,stop.Token);await s.WriteAsync(new byte[]{5,0},stop.Token);
   var head=new byte[4];await s.ReadExactlyAsync(head,stop.Token);byte[] addr;
   if(head[3]==1)addr=new byte[4];else if(head[3]==4)addr=new byte[16];else{var size=new byte[1];await s.ReadExactlyAsync(size,stop.Token);addr=new byte[size[0]];}
   await s.ReadExactlyAsync(addr,stop.Token);var host=head[3]==3?Encoding.ASCII.GetString(addr):new IPAddress(addr).ToString();
   if(!IPAddress.TryParse(host,out var ip)||!IPAddress.IsLoopback(ip))throw new IOException("non-loopback prohibited");
   var port=new byte[2];await s.ReadExactlyAsync(port,stop.Token);using var upstream=new TcpClient();await upstream.ConnectAsync(ip,port[0]*256+port[1],stop.Token);Interlocked.Increment(ref Connections);
   await s.WriteAsync(new byte[]{5,0,0,1,127,0,0,1,0,0},stop.Token);var u=upstream.GetStream();await Task.WhenAny(s.CopyToAsync(u,stop.Token),u.CopyToAsync(s,stop.Token));
  }catch(Exception e)when(e is IOException or SocketException or OperationCanceledException){}
 }
 public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await loop;stop.Dispose();}
}

sealed class FixedRegistrar:IDeviceRegistrar
{
 public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken ct)=>Task.FromResult(new RegisteredDevice("fixture-device",DateTimeOffset.UtcNow));
 public Task RetireAsync(RegisteredDevice d,CancellationToken ct)=>Task.CompletedTask;
}
sealed class ProxyFaultVerifier(bool http503=false):IAccountVerifier
{
 public List<string> Devices=[],Routes=[];
 public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken ct){Devices.Add(r.Device!.Id);Routes.Add(r.ProxyAddress);return Task.FromResult(new AccountVerificationResult(AccountOutcome.Timeout,Evidence:http503?new(503,"NET_SERVER"):new(null,"NET_PROXY",Reason:"synthetic ProxyTunnelError"),Retryable:true));}
}

sealed class PrepareFaultVerifier:IAccountVerifier,IAccountVerifierPreparation
{
 public int PrepareCalls,VerifyCalls;
 public Task PrepareForAccountAsync(RegisteredDevice? d,RequestStageRunner stages,CancellationToken ct){if(Interlocked.Increment(ref PrepareCalls)<=5)throw new IOException("Anisette get_headers fixture");return Task.CompletedTask;}
 public bool IsReadyForAccount(RegisteredDevice? d)=>PrepareCalls>=6;
 public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken ct){Interlocked.Increment(ref VerifyCalls);return Task.FromResult(new AccountVerificationResult(AccountOutcome.PasswordCorrect));}
}
