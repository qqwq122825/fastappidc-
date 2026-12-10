using OfflineFixtures;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Reflection;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Apple;
using Node.Engine.Verification;
using Node.Probes;

internal static class ProxyArchitectureTests
{
 public static IEnumerable<(string Name,Func<Task> Run)> Cases()
 {
  yield return ("Connection test extracts exactly1 without changing saved URL and independently checks Google/exit",Connectivity);
  yield return ("Public header use16 refreshes exactly once before dispatch, preserving generation evidence",Headers16);
  yield return ("Header reuse option change is honored even in direct-header mode",HeaderOptionChange);
  yield return ("A cached proxy-bound device can be reused on a new healthy SOCKS5 route",CrossRoutePoolReuse);
  yield return ("One worker rotates a healthy SOCKS5 entry after the configured account limit",HealthyEntryRotation);
  yield return ("Default low-IP mode keeps sharing one healthy entry without count rotation",DefaultLowIpMode);
  yield return ("Per-stage timeout traces retain concurrent row and IP:port context without raw exception secrets",StageContexts);
  yield return ("Cached17 recover header preparation while3 missing devices cannot stop their work",Cached17);
  yield return ("Preparation timeout at accountRetry0 changes route and keeps preparing",PreparationRetry);
  yield return ("Replacement Anisette failure retries the row instead of stopping the task",ReplacementHeaderRetry);
  yield return ("Retry keeps the last-use device until the account finishes",ExhaustedDeviceRetry);
  yield return ("No ready devices keeps preparing until stop without consuming account rows",CancelPreparation);
  yield return ("All Anisette providers unavailable keeps retrying until user stops",UnavailableProviderRetries);
  yield return ("Debug task records exact timed-out step, budget and actual entry IP:port",DebugTask);
  yield return ("HTTP403 preparation remains worker-local and retries until user stops",AccessDenied);
 }
 static void Check(bool condition,string message){if(!condition)throw new InvalidOperationException(message);}
 static void Set(object value,string property,object data){var p=value.GetType().GetProperty(property)??throw new Exception("missing setting "+property);p.SetValue(value,data);}
 static object Get(object value,string property)=>value.GetType().GetProperty(property)!.GetValue(value)!;
 static string Root(){var path=Path.Combine(Path.GetTempPath(),"node-proxy-architecture-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(path);return path;}
 static async Task<DataFileView> Done(DataFileWorkspace lab,string id,int seconds=10){var deadline=DateTime.UtcNow.AddSeconds(seconds);while(true){var v=lab.Get("self",id);if(v.State!="Running"){await Task.Delay(30);return lab.Get("self",id);}Check(DateTime.UtcNow<deadline,"task stuck: "+v.LatestIssue);await Task.Delay(5);}}
 static async Task Until(Func<bool> ready,int seconds=10){var deadline=DateTime.UtcNow.AddSeconds(seconds);while(!ready()){Check(DateTime.UtcNow<deadline,"barrier deadline");await Task.Delay(5);}}
 static async Task Connectivity()
 {
  var type=typeof(GoogleProbeExecutor).Assembly.GetType("Node.Probes.ProxyConnectivityService")??throw new Exception("single-proxy connectivity service missing");
  const string url="http://usapi.udealproxy.com:7777/iplist?fixture=preserved&num=200&x=a%2Bb";var settings=new ProxyApiSettings{SourceUrl=url,Concurrency=2000,TimeoutSeconds=1,RetryCount=5};var fetch=0;var hosts=new List<string>();
  Func<ProxyPoolImportRequest,CancellationToken,Task<ProxyPoolImportResult>> importer=(request,token)=>{fetch++;Check(request.SourceUrl.Contains("num=1")&&!request.SourceUrl.Contains("num=200")&&request.SourceUrl.Contains("fixture=preserved")&&request.SourceUrl.Contains("x=a%2Bb"),"extraction URL params");return Task.FromResult(new ProxyPoolImportResult{Outcome="Imported",LatestNodes=[new(){Address="192.0.2.12:1080"}]});};
  Func<ProbeRequest,GoogleProbeExecutor> executor=request=>{Check(request.Count==1&&request.Concurrency==1&&request.RetryCount==0,"test may not inherit bulk/retry settings");return new(request,new Handler(message=>{hosts.Add(message.RequestUri!.Host);return message.RequestUri.Host=="www.google.com"?new(HttpStatusCode.Forbidden){Content=new StringContent("blocked")}:new(HttpStatusCode.OK){Content=new StringContent("{\"ip\":\"203.0.113.12\"}")};}));};
  var task=(Task)type.GetMethod("TestAsync")!.Invoke(Activator.CreateInstance(type),[settings,CancellationToken.None,importer,executor])!;await task;var result=Get(task,"Result");
  Check(fetch==1&&settings.SourceUrl==url&&hosts.SequenceEqual(new[]{"www.google.com","api.ipify.org"}),"one extraction plus two independent checks");
  Check((int)Get(result,"GoogleStatus")==403&&(string)Get(result,"ExitIp")=="203.0.113.12"&&(string)Get(result,"Outcome")=="Failed","Google challenge not hidden by successful exit");
 }
 static Func<object,ValueTask> Capture(List<object> records)=>value=>{lock(records)records.Add(value);return ValueTask.CompletedTask;};
 static void Observe(RequestStageRunner runner,List<object> records)
 {
  var property=runner.GetType().GetProperty("Observer")??throw new Exception("request-stage observer missing");var callback=Capture(records);var parameter=Expression.Parameter(property.PropertyType.GenericTypeArguments[0]);
  var invoke=Expression.Invoke(Expression.Constant(callback),Expression.Convert(parameter,typeof(object)));property.SetValue(runner,Expression.Lambda(property.PropertyType,invoke,parameter).Compile());
 }
 static IDisposable Scope(RequestStageRunner runner,long line,string proxy)=>(IDisposable)(runner.GetType().GetMethod("BeginScope")??throw new Exception("request-stage route scope missing")).Invoke(runner,[line,1,proxy])!;
 static async Task Headers16()
 {
  var records=new List<object>();var runner=new RequestStageRunner(TimeSpan.FromSeconds(1));Observe(runner,records);var root=Root();var store=new AppleDeviceStateStore(root);var id=store.LoadOrCreate("slot-0");id.AdiPb="AQID";store.Save("slot-0",id);var calls=0;
  var settings=new AppleVerificationSettings{DeviceDirectory=root,AnisetteOrigins=["http://fixture.invalid"],ExtraCaPem=null};
  var handler=new Handler(_=>{calls++;return new(HttpStatusCode.OK){Content=new StringContent("{\"result\":\"Headers\",\"X-Apple-I-MD\":\"new\",\"X-Apple-I-MD-M\":\"mdm\",\"X-Apple-I-MD-RINFO\":\"1\"}")};});
  var anisette=new AppleAnisetteClient(settings,store,new HttpClient(handler),new HttpClient(handler));var initial=new ApplePublicHeaders("old","mdm","1","lu",id.DeviceId,id.Profile.ClientInfo,id.Profile.UserAgent,"en_US","US");
  var context=new AppleDeviceContext("slot-0",id.Profile,initial,Stopwatch.GetTimestamp(),"",false,15);var device=new RegisteredDevice(id.DeviceId,DateTimeOffset.UtcNow,context);IAppleHeadersSource source=new AppleHeadersSource(anisette,settings);
  var overload=typeof(IAppleHeadersSource).GetMethod("GetAsync",[typeof(RegisteredDevice),typeof(RequestStageRunner),typeof(CancellationToken)])??throw new Exception("stage-aware header source missing");
  for(var i=1;i<=16;i++){using var scope=Scope(runner,i,"192.0.2.20:1080");var task=(Task<ApplePublicHeaders>)overload.Invoke(source,[device,runner,CancellationToken.None])!;var header=await task;Check(header.Md==(i<=15?"old":"new"),"header generation before task"+i);}
  Check(calls==1&&context.Uses==1,"use16 must refresh once and reset use to1");Check(records.Any(r=>(string)Get(r,"Stage")=="公共头/缓存领取"&&((string)Get(r,"Detail")).Contains("refreshed=true")),"refresh evidence missing");
 }
 sealed class Bound(int limit,string proxyAddress="",bool throughProxy=false):IProxyBoundDevice{public string ProxyAddress{get;set;}=proxyAddress;public bool PublicHeadersThroughProxy{get;}=throughProxy;public int ReuseLimit=>limit;}
 sealed class OptionRegistrar:IDeviceRegistrar
 {
  public int Calls,MoveCalls,RebindCalls;public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken t)=>Task.FromResult(new RegisteredDevice("option-"+Interlocked.Increment(ref Calls),DateTimeOffset.UtcNow,new Bound(r.PublicHeaderReuse,r.ProxyAddress,r.PublicHeadersThroughProxy)));
  public Task RetireAsync(RegisteredDevice d,CancellationToken t)=>Task.CompletedTask;
  public Task MoveProxyAsync(RegisteredDevice d,string address,CancellationToken t){Interlocked.Increment(ref MoveCalls);((Bound)d.State!).ProxyAddress=address;return Task.CompletedTask;}
  public Task RebindProxyAsync(RegisteredDevice d,string address,CancellationToken t){Interlocked.Increment(ref RebindCalls);((Bound)d.State!).ProxyAddress=address;return Task.CompletedTask;}
 }
 static async Task HeaderOptionChange(){var reg=new OptionRegistrar();var pool=new DevicePool(reg,TimeSpan.Zero);await using(var first=await pool.RentAsync(new("self","a",0,PublicHeaderReuse:15),15,default)){}await using var second=await pool.RentAsync(new("self","b",0,PublicHeaderReuse:1),15,default);Check(reg.Calls==2&&((Bound)second.Device.State!).ReuseLimit==1,"direct header reuse option ignored");}
 static async Task CrossRoutePoolReuse(){var reg=new OptionRegistrar();var pool=new DevicePool(reg,TimeSpan.Zero);await using(var first=await pool.RentAsync(new("self","a",0,ProxyAddress:"192.0.2.1:1080",PublicHeadersThroughProxy:true),100,default)){}await using var second=await pool.RentAsync(new("self","b",0,ProxyAddress:"192.0.2.2:1080",PublicHeadersThroughProxy:true),100,default);Check(reg.Calls==1&&second.Device.State is Bound,"route rotation discarded a reusable cached device");}
 sealed class RouteVerifier:IAccountVerifier
 {
  public ConcurrentQueue<string> Routes=[];
  public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token){Routes.Enqueue(request.ProxyAddress);return Task.FromResult(new AccountVerificationResult(AccountOutcome.PasswordCorrect,Evidence:new(200,"FIXTURE_OK",IsSimulated:true)));}
 }
 static async Task HealthyEntryRotation()
 {
  await using var first=new Socks();await using var second=new Socks();await using var third=new Socks();var verifier=new RouteVerifier();var reg=new OptionRegistrar();var (lab,ready)=await Workspace(reg,verifier,5);
  using(lab){var options=Options(1) with{UseProxyFlow=true,PublicHeadersThroughProxy=true,ProxyMaxUses=2,DeviceMaxUses=100};var result=await Done(lab,lab.StartSimulation("self",ready.Id,options,[new(){Address=first.Address},new(){Address=second.Address},new(){Address=third.Address}]).Id);var routes=verifier.Routes.ToArray();Check(result.State=="Completed"&&routes.Length==5,"rotation fixture did not finish");Check(routes[0]==routes[1]&&routes[2]==routes[3]&&routes[0]!=routes[2]&&routes[2]!=routes[4],"expected groups 2,2,1 on three healthy entries: "+string.Join(',',routes));Check(result.ProxyPoolEvicted==0&&result.ProxyMaxUses==2,"healthy rotation must not quarantine entries");Check(result.ProxyPoolTarget==200&&result.ProxyNodeCount==3&&result.ProxyActiveNodeCount==1&&result.ProxySlotsPerNodeMin==1&&result.ProxySlotsPerNodeMax==1,"requested target must stay200 while actual first response remains immediately usable");Check(reg.MoveCalls==2&&reg.RebindCalls==0,$"healthy rotation refreshed headers: move={reg.MoveCalls} rebind={reg.RebindCalls}");}
 }
 static async Task DefaultLowIpMode()
 {
  await using var first=new Socks();await using var second=new Socks();var verifier=new RouteVerifier();var reg=new OptionRegistrar();var (lab,ready)=await Workspace(reg,verifier,5);
  using(lab){var options=Options(1) with{UseProxyFlow=true,PublicHeadersThroughProxy=true,DeviceMaxUses=100};var result=await Done(lab,lab.StartSimulation("self",ready.Id,options,[new(){Address=first.Address},new(){Address=second.Address}]).Id);var routes=verifier.Routes.ToArray();Check(result.State=="Completed"&&routes.Length==5,"low-IP fixture did not finish");Check(routes.Distinct().Count()==1,"default mode rotated a healthy IP by account count");Check(result.ProxyMaxUses==0&&reg.MoveCalls==0&&reg.RebindCalls==0,"default low-IP mode must rotate only for TTL/quality events");}
 }
 static async Task StageContexts()
 {
  var records=new List<object>();var runner=new RequestStageRunner(TimeSpan.FromMilliseconds(40));Observe(runner,records);
  async Task Run(long row,string proxy,bool timeout){using var scope=Scope(runner,row,proxy);try{await runner.RunAsync("fixture-step",async ct=>{if(timeout)await Task.Delay(500,ct);else await Task.Delay(5,ct);},default);}catch(RequestStageTimeoutException){}}
  await Task.WhenAll(Run(1,"192.0.2.1:1001",true),Run(2,"192.0.2.2:1002",false));Check(records.Count==2,"one final observation per request");
  Check(records.Any(r=>(long)Get(r,"LineNumber")==1&&(string)Get(r,"ProxyAddress")=="192.0.2.1:1001"&&(string)Get(r,"Outcome")=="Timeout"),"timeout route attribution");
  Check(records.Any(r=>(long)Get(r,"LineNumber")==2&&(string)Get(r,"ProxyAddress")=="192.0.2.2:1002"&&(string)Get(r,"Outcome")=="Success"),"async contexts leaked");
 }
 sealed class Registrar(Func<DeviceRegistrationRequest,int,CancellationToken,Task> prepare):IDeviceRegistrar
 {
  public int Calls;public ConcurrentQueue<string> Routes=[];public ConcurrentDictionary<int,int> PerWorker=[];
  public async Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken token){var registration=Interlocked.Increment(ref Calls);Routes.Enqueue(r.ProxyAddress);var n=PerWorker.AddOrUpdate(r.WorkerSlot,1,(_,v)=>v+1);await prepare(r,n,token);return new("fixture-"+r.WorkerSlot+(r.ForceNewIdentity?"-fresh-"+registration:""),DateTimeOffset.UtcNow);}
  public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
 }
 sealed class Verifier: IAccountVerifier
 {
  public int Calls;public bool Timeout;
  public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
  {
   Interlocked.Increment(ref Calls);if(Timeout)await request.Stages!.RunAsync("fixture/exact-timeout-step",ct=>Task.Delay(3000,ct),token);else await Task.Delay(20,token);
   return new(AccountOutcome.PasswordCorrect,Evidence:new(200,"FIXTURE_OK",IsSimulated:true));
  }
 }
 sealed class RecoveringVerifier:IAccountVerifier
 {
  public int Calls;
  public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)=>Task.FromResult(Interlocked.Increment(ref Calls)==1?new AccountVerificationResult(AccountOutcome.Timeout,RetireDevice:true,Evidence:new(null,"ANISETTE"),Retryable:true):new AccountVerificationResult(AccountOutcome.PasswordCorrect,Evidence:new(200,"FIXTURE_OK",IsSimulated:true)));
 }
 static async Task<(DataFileWorkspace Lab,DataFileView Ready)> Workspace(IDeviceRegistrar registrar,IAccountVerifier verifier,int rows)
 {var root=Root();var file=Path.Combine(root,"synthetic.txt");await File.WriteAllTextAsync(file,string.Join('\n',Enumerable.Range(1,rows).Select(i=>$"fixture{i}----OnlySynthetic")));var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),registrar,verifier);return(lab,lab.StartLocal("self",file,true));}
 static FileSimulationRequest Options(int concurrency){var o=new FileSimulationRequest{UseDevicePool=true,DeviceCooldownSeconds=0,Concurrency=concurrency,ProxyRetryCount=0,ProxyTimeoutSeconds=1,DelayMs=1};Set(o,"KeepPreparingDevices",true);return o;}
 static async Task Cached17()
 {
  var reg=new Registrar(async (r,n,t)=>{if(r.WorkerSlot>=17)await Task.Delay(10000,t);if(n==1)throw new InvalidOperationException("Anisette header temporary failure",new HttpRequestException("fixture no secret output"));});var verify=new Verifier();var (lab,ready)=await Workspace(reg,verify,100);
  using(lab){var result=await Done(lab,lab.StartSimulation("self",ready.Id,Options(20)).Id);Check(result.State=="Completed"&&result.RowsCommitted==100&&verify.Calls==100,"recovering cached17 must process work without waiting for missing3: "+result.Error);Check(reg.PerWorker.Where(p=>p.Key<17).Any(p=>p.Value>=2),"cached header failures were not retried");}
 }
 static async Task PreparationRetry()
 {
  await using var first=new Socks();await using var second=new Socks();var reg=new Registrar((r,n,t)=>n<=3?Task.FromException(new RequestStageTimeoutException("设备注册/fixture",TimeSpan.FromSeconds(1),new OperationCanceledException())):Task.CompletedTask);var (lab,ready)=await Workspace(reg,new Verifier(),1);
  using(lab){var options=Options(1) with{UseProxyFlow=true,PublicHeadersThroughProxy=true,DebugMode=true,ProxyRetryCount=3};var result=await Done(lab,lab.StartSimulation("self",ready.Id,options,[new(){Address=first.Address},new(){Address=second.Address}]).Id);Check(result.State=="Completed"&&result.RowsCommitted==1&&reg.Routes.Distinct().Count()==2,"three consecutive preparation failures must switch entry at accountRetry0");Check(result.ProxyPoolEvicted==1&&result.ProxyEntryFailures>=1,"low-IP registration/header score threshold must retire the failed entry");}
 }
 static async Task ReplacementHeaderRetry()
 {
  await using var first=new Socks();await using var second=new Socks();await using var third=new Socks();await using var fourth=new Socks();await using var fifth=new Socks();
  var reg=new Registrar((r,n,t)=>n is >=2 and <=4?Task.FromException(new InvalidOperationException("Anisette 公共头获取失败（所有注入服务器均不可用）。",new HttpRequestException("fixture connection reset",new IOException("fixture transport")))):Task.CompletedTask);
  var verify=new RecoveringVerifier();var (lab,ready)=await Workspace(reg,verify,1);
  using(lab){var options=Options(1) with{UseProxyFlow=true,ProxyRetryCount=1};var result=await Done(lab,lab.StartSimulation("self",ready.Id,options,[new(){Address=first.Address},new(){Address=second.Address},new(){Address=third.Address},new(){Address=fourth.Address},new(){Address=fifth.Address}]).Id,15);Check(result.State=="Completed"&&result.RowsCommitted==1&&result.Counts["PasswordCorrect"]==1&&result.Counts["Other"]==0,$"replacement failure became an account classification: state={result.State} error={result.Error}");Check(reg.Calls==1&&verify.Calls==2,$"public-header recovery must keep the provisioned device and not spend the account retry budget; registrations={reg.Calls} verifications={verify.Calls}");}
 }
 static async Task ExhaustedDeviceRetry()
 {
  await using var first=new Socks();await using var second=new Socks();var reg=new Registrar((r,n,t)=>Task.CompletedTask);var verify=new RecoveringVerifier();var (lab,ready)=await Workspace(reg,verify,1);
  using(lab){var options=Options(1) with{UseProxyFlow=true,ProxyRetryCount=3,DeviceMaxUses=1};var result=await Done(lab,lab.StartSimulation("self",ready.Id,options,[new(){Address=first.Address},new(){Address=second.Address}]).Id);Check(result.State=="Completed"&&result.RowsCommitted==1&&result.Counts["PasswordCorrect"]==1,$"exhausted retry stopped task: state={result.State} error={result.Error}");Check(reg.Calls==1&&verify.Calls==2,$"last-use retry replaced the device: registrations={reg.Calls} verifications={verify.Calls}");}
 }
 static async Task CancelPreparation()
 {
  var reg=new Registrar((r,n,t)=>Task.FromException(new RequestStageTimeoutException("设备注册/fixture",TimeSpan.FromSeconds(1),new OperationCanceledException())));var (lab,ready)=await Workspace(reg,new Verifier(),1);
  using(lab){var task=lab.StartSimulation("self",ready.Id,Options(1));await Until(()=>reg.Calls>=3);Check(lab.Get("self",task.Id).State=="Running"&&lab.Get("self",task.Id).RowsCommitted==0,"persistent preparation ended or consumed account");lab.Cancel("self",task.Id);var done=await Done(lab,task.Id);Check(done.State=="Cancelled"&&done.DeviceLeased==0&&done.DeviceRegistering==0,"stop did not release preparation");}
 }
 static async Task UnavailableProviderRetries()
 {
  var reg=new Registrar((r,n,t)=>Task.FromException(new InvalidOperationException("Anisette provisioning 失败（所有注入服务器均不可用）。",new InvalidDataException("fixture provider response"))));var (lab,ready)=await Workspace(reg,new Verifier(),1);
  using(lab){var task=lab.StartSimulation("self",ready.Id,Options(1));await Task.Delay(250);var live=lab.Get("self",task.Id);Check(live.State=="Running"&&live.RowsCommitted==0,$"temporary provider outage stopped task: state={live.State} error={live.Error}");await Until(()=>reg.Calls>=2,5);lab.Cancel("self",task.Id);var done=await Done(lab,task.Id);Check(done.State=="Cancelled"&&reg.Calls>=2,"provider outage did not keep retrying until explicit stop");}
 }
 static async Task DebugTask()
 {
  await using var socks=new Socks();var reg=new Registrar((r,n,t)=>Task.CompletedTask);var (lab,ready)=await Workspace(reg,new Verifier{Timeout=true},1);
  using(lab){var options=Options(1) with{UseProxyFlow=true,DebugMode=true,DeferredTimeoutLimit=0};var result=await Done(lab,lab.StartSimulation("self",ready.Id,options,[new(){Address=socks.Address}]).Id);Check(result.State=="Completed"&&result.Counts["Timeout"]==1,"timeout row outcome");var trace=lab.DebugTrace("self",result.Id,0,500);var item=trace.Items.SingleOrDefault(x=>x.Stage=="fixture/exact-timeout-step");Check(item is not null&&item.ProxyAddress==socks.Address&&item.Outcome.StartsWith("Timeout"),"missing exact stage or IP:port");Check((string)Get(item!,"FailureKind")=="Timeout"&&(double)Get(item!,"TimeoutSeconds")==1,"missing budget/cause fields");var sample=Environment.GetEnvironmentVariable("NODE_DEBUG_SAMPLE_OUT");if(!string.IsNullOrEmpty(sample))File.Copy(Path.Combine(Path.GetDirectoryName(lab.HistoryDatabasePath)!,result.ResultDirectory,"attempts.jsonl"),sample,true);}
 }
 static async Task AccessDenied()
 {
  var reg=new Registrar((r,n,t)=>Task.FromException(new InvalidOperationException("Anisette denied",new HttpRequestException("fixture",null,HttpStatusCode.Forbidden))));var (lab,ready)=await Workspace(reg,new Verifier(),1);
  using(lab){var task=lab.StartSimulation("self",ready.Id,Options(1));await Task.Delay(250);var live=lab.Get("self",task.Id);Check(live.State=="Running"&&live.RowsCommitted==0,$"HTTP403 stopped task: state={live.State} error={live.Error}");await Until(()=>reg.Calls>=2,5);lab.Cancel("self",task.Id);var done=await Done(lab,task.Id);Check(done.State=="Cancelled"&&reg.Calls>=2,"HTTP403 did not keep retrying until explicit stop");}
 }
 sealed class Handler(Func<HttpRequestMessage,HttpResponseMessage> respond):HttpMessageHandler{protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage m,CancellationToken t)=>Task.FromResult(respond(m));}
 sealed class Socks:IAsyncDisposable
 {
  readonly TcpListener listener=new(IPAddress.Loopback,0);readonly CancellationTokenSource stop=new();readonly Task loop;readonly ConcurrentBag<Task> clients=[];public string Address{get;}
  public Socks(){listener.Start();Address="127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;loop=Accept();}
  async Task Accept(){try{while(true){var client=await listener.AcceptTcpClientAsync(stop.Token);clients.Add(Handle(client));}}catch(OperationCanceledException){}catch(ObjectDisposedException){}}
  async Task Handle(TcpClient client){try{using(client){var stream=client.GetStream();var bytes=new byte[3];await stream.ReadExactlyAsync(bytes,stop.Token);await stream.WriteAsync(new byte[]{5,0},stop.Token);}}catch(OperationCanceledException){}}
  public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await loop;await Task.WhenAll(clients);stop.Dispose();}
 }
}
