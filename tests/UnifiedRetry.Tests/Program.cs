using OfflineFixtures;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Apple;
using Node.Engine.Verification;
var cases=new List<object>();var specs=new List<Spec>();
foreach(var ec in new long[]{-332000,-22404,-22405,-1}){var value=ec;specs.Add(new("EC:"+ec,()=>FromEc(value,""),"Timeout"));}
specs.Add(new("EC:-1_screenshot",()=>FromEc(-1,"We cannot process your request, please try again later."),"Timeout"));
specs.Add(new("NET_PROXY",()=>new(AccountOutcome.Timeout,Evidence:new(null,"NET_PROXY"),Retryable:true),"Timeout"));
specs.Add(new("NET_NETWORK",()=>new(AccountOutcome.Timeout,Evidence:new(null,"NET_NETWORK"),Retryable:true),"Timeout"));
foreach(var text in new[]{"This action could not be completed. Try again.","This action cannot be completed at this time."}){var value=text;specs.Add(new(AppleVerdict.Classify(null,text).Code,()=>FromEc(null,value),"Timeout"));}
foreach(var status in new[]{407,429,500,502,503,504,404,501}){var value=status;specs.Add(new("HTTP:"+status,()=>HttpFailure(value),"Timeout"));}
foreach(var code in new[]{"NET_TIMEOUT","STAGE_TIMEOUT","NET_PROXY","NET_TLS","NET_NETWORK"}){var value=code;specs.Add(new(code,()=>new(AccountOutcome.Timeout,Evidence:new(null,value){IsTimeout=value is "NET_TIMEOUT" or "STAGE_TIMEOUT"},Retryable:true),"Timeout"));}
specs.Add(new("Other_explicit_retry",()=>new(AccountOutcome.Other,Evidence:new(null,"EXPLICIT_RETRY"),Retryable:true),"Timeout"));
specs.Add(new("Other_replace_device_hint",()=>new(AccountOutcome.Other,RetireDevice:true,Evidence:new(null,"REPLACE_HINT"),Recovery:RecoveryAction.ReplaceIpAndDevice),"Timeout"));
specs.Add(new("timeout_retire_hint",()=>new(AccountOutcome.Timeout,RetireDevice:true,Evidence:new(null,"NET_TIMEOUT"){IsTimeout=true}),"Timeout"));
specs.Add(new("throw_timeout",()=>throw new TimeoutException("fixture deadline"),"Timeout"));
specs.Add(new("throw_stage_timeout",()=>throw new RequestStageTimeoutException("GSA/init",TimeSpan.FromSeconds(1),new OperationCanceledException()),"Timeout"));
specs.Add(new("throw_socket",()=>throw new SocketException(10048),"Timeout"));
specs.Add(new("throw_io",()=>throw new IOException("fixture transport"),"Timeout"));
specs.Add(new("throw_http",()=>throw new HttpRequestException("fixture transport"),"Timeout"));
specs.Add(new("throw_tls",()=>throw new System.Security.Authentication.AuthenticationException("fixture tls"),"Timeout"));
specs.Add(new("throw_header_after_claim",()=>throw new InvalidOperationException("Anisette 公共头 fixture failure"),"Timeout"));
specs.Add(new("throw_nested_transport",()=>throw new AggregateException(new IOException("fixture nested")),"Timeout"));
foreach(var ec in new long[]{-3000303,-22421,-987654}){var value=ec;specs.Add(new("unknown_EC:"+ec,()=>FromEc(value,"Error Description not available"),"Other"));}
specs.Add(new("missing_EC",()=>FromEc(null,""),"Other"));
specs.Add(new("password_incorrect",()=>FromEc(-20101,"Enter the correct password for this Apple Account"),"PasswordIncorrect"));
specs.Add(new("locked",()=>FromEc(-1,"account is locked"),"Locked"));
specs.Add(new("not_activated",()=>FromEc(-1,"not active"),"NotActivated"));
specs.Add(new("not_exists",()=>FromEc(-1,"the account does not exist"),"NotExists"));
specs.Add(new("two_factor",()=>new(AccountOutcome.TwoFactor,Evidence:new(200,"AU:repair")),"TwoFactor"));
specs.Add(new("password_correct",()=>new(AccountOutcome.PasswordCorrect,Evidence:new(200,"EC:0")),"PasswordCorrect"));
specs.Add(new("explicit_verdict_ignores_conflicting_retry_hint",()=>new(AccountOutcome.PasswordIncorrect,RetireDevice:true,Evidence:new(200,"FIXTURE_EXPLICIT_VERDICT"),Retryable:true,Recovery:RecoveryAction.ReplaceDevice),"PasswordIncorrect"));
specs.Add(new("unexpected_format",()=>throw new FormatException("fixture invalid payload"),"Other"));
foreach(var spec in specs)await Run(spec,2,false);
foreach(var spec in specs.Where(x=>x.Expected=="Timeout").Take(5))await Run(spec,0,false);
await Run(specs[0],2,true);
var fallback=new RebindOnly();await ((IDeviceRegistrar)fallback).MoveProxyAsync(new("fixture",DateTimeOffset.UtcNow),"127.0.0.1:1",default);Check(fallback.Rebind==0,"default move still calls forced header rebind");cases.Add(new{scenario="default_move_never_forces_rebind",fallback.Rebind});
var report=JsonSerializer.Serialize(new{allPassed=true,externalRequests=0,scope="offline synthetic result/exception matrix, loopback SOCKS greeting only; no real account/provider requests",cases},new JsonSerializerOptions{WriteIndented=true});File.WriteAllText(args[0],report);Console.WriteLine(report);
AccountVerificationResult FromEc(long? ec,string text){var v=AppleVerdict.Classify(ec,text);return new(v.Outcome,Evidence:new(200,v.Code,Reason:v.Detail),Retryable:AppleVerdict.IsRetryCode(v.Code));}
AccountVerificationResult HttpFailure(int status)=>(AccountVerificationResult)typeof(AppleGsaVerifier).GetMethod("HttpFailure",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[status,null])!;
void Check(bool value,string message){if(!value)throw new Exception(message);}
async Task Run(Spec spec,int retries,bool single)
{
 await using var a=new Socks();await using var b=new Socks();await using var c=new Socks();await using var d=new Socks();var dir=Path.Combine(Path.GetTempPath(),"v18-retry-matrix-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var input=Path.Combine(dir,"fixture.txt");File.WriteAllText(input,"fixture1----mock\nfixture2----mock\n");var reg=new Registrar();var verifier=new Verifier(spec);using var lab=OfflineWorkspace.Create(Path.Combine(dir,"data"),deviceRegistrar:reg,accountVerifier:verifier);var ready=lab.StartLocal("self",input,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,UseDevicePool=true,DeviceMaxUses=100,DeviceCooldownSeconds=0,UseProxyFlow=true,PublicHeadersThroughProxy=true,PublicHeaderReuse=100,ProxyRetryCount=retries,DeferredTimeoutLimit=0,ProxyTimeoutSeconds=1,ProxyTtlSeconds=60,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=20},single?[new(){Address=a.Address,ProxyKind=ProxyKind.Socks5}]:[new(){Address=a.Address,ProxyKind=ProxyKind.Socks5},new(){Address=b.Address,ProxyKind=ProxyKind.Socks5},new(){Address=c.Address,ProxyKind=ProxyKind.Socks5},new(){Address=d.Address,ProxyKind=ProxyKind.Socks5}]);var watch=Stopwatch.StartNew();DataFileView final;while((final=lab.Get("self",job.Id)).State=="Running"){if(watch.ElapsedMilliseconds>20000)throw new TimeoutException(spec.Name+":"+final.LatestIssue);await Task.Delay(10);}var row=lab.Page("self",job.Id,"all",1,100).Rows.Single(x=>x.LineNumber==1);var expectedCalls=spec.Expected=="Timeout"&&!single?retries+1:1;
 // EC:-1 retires the exit that refused the request: one per attempt, and only once when the
// same entry is retried (a repeated Evict on an already-removed node is a no-op). Apple-side
// transient codes must not remove anything.
 if(spec.Name.StartsWith("EC:-1")||spec.Name is "NET_PROXY" or "NET_NETWORK")Check(final.ProxyPoolEvicted==(single?1:retries+1),spec.Name+" evicted:"+final.ProxyPoolEvicted);
 else if(spec.Name is "EC:-332000" or "EC:-22404" or "EC:-22405" or "Other_explicit_retry")Check(final.ProxyPoolEvicted==0,spec.Name+" evicted:"+final.ProxyPoolEvicted);
 Check(final.State=="Completed"&&final.RowsCommitted==2&&final.RowsRecovered==0,spec.Name+" lost/placeholder row");Check(row.Status==spec.Expected,spec.Name+" category:"+row.Status);Check(verifier.FirstCalls==expectedCalls,spec.Name+" calls:"+verifier.FirstCalls);Check(reg.Registered==1&&reg.Rebind==0&&verifier.Devices.Distinct().Count()==1,spec.Name+" forced header/device replacement");Check(final.DeferredTimeoutsQueued==0&&final.DeferredRetriesCompleted==0,spec.Name+" extra end queue");Check(final.DeviceUsesStarted==2,spec.Name+" logical account use overcharged");Check(reg.Move==(spec.Expected=="Timeout"&&!single?retries+1:0),spec.Name+" route count:"+reg.Move);cases.Add(new{scenario=spec.Name,retries,singleRoute=single,calls=verifier.FirstCalls,row.Status,row.BusinessCode,row.HttpStatus,row.TimeoutCount,reg.Registered,reg.Rebind,reg.Move,final.DeferredTimeoutsQueued,final.RowsRecovered,final.DeviceUsesStarted});
}
record Spec(string Name,Func<AccountVerificationResult> Response,string Expected);
sealed class Bound(string address,int limit):IProxyBoundDevice{public string ProxyAddress{get;set;}=address;public bool PublicHeadersThroughProxy=>true;public int ReuseLimit=>limit;}
sealed class Registrar:IDeviceRegistrar
{
 public int Registered,Rebind,Move;public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken ct)=>Task.FromResult(new RegisteredDevice("fixture-device-"+(++Registered),DateTimeOffset.UtcNow,new Bound(r.ProxyAddress,r.PublicHeaderReuse)));
 public Task RetireAsync(RegisteredDevice d,CancellationToken ct)=>Task.CompletedTask;
 public Task RebindProxyAsync(RegisteredDevice d,string address,CancellationToken ct){Rebind++;throw new Exception("forced headers forbidden in this fixture");}
 public Task MoveProxyAsync(RegisteredDevice d,string address,CancellationToken ct){Move++;((Bound)d.State!).ProxyAddress=address;return Task.CompletedTask;}
}
sealed class Verifier(Spec spec):IAccountVerifier
{
 public int FirstCalls;public List<string> Devices=[];
 public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken ct){Devices.Add(r.Device!.Id);if(r.Record.LineNumber!=1)return Task.FromResult(new AccountVerificationResult(AccountOutcome.PasswordCorrect));FirstCalls++;return Task.FromResult(spec.Response());}
}
sealed class RebindOnly:IDeviceRegistrar
{
 public int Rebind;public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken ct)=>throw new NotSupportedException();public Task RetireAsync(RegisteredDevice d,CancellationToken ct)=>Task.CompletedTask;public Task RebindProxyAsync(RegisteredDevice d,string address,CancellationToken ct){Rebind++;return Task.CompletedTask;}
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
