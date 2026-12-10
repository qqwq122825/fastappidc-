using OfflineFixtures;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
var root=Path.Combine(Path.GetTempPath(),"deferred-v25-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);var passed=0;
void Check(bool ok,string why){if(!ok)throw new Exception(why);}
async Task Until(Func<bool> test){var timer=Stopwatch.StartNew();while(!test()){if(timer.ElapsedMilliseconds>18000)throw new TimeoutException("fixture barrier");await Task.Delay(10);}}
async Task End(Harness h){await Until(()=>!h.Ws.IsBusy&&h.View.State!="Running");}
void Emit(string name,object value){passed++;Console.WriteLine(JsonSerializer.Serialize(new{name,value}));}
foreach(var name in new[]{"screen8","cap","business_cap","disabled","explicit","other_retryable","prepare_failure","expired_before_send","stop_prepare","stop_business","slow_cleanup","fatal_session","dynamic_new_batch"}){
 await using var h=new Harness(Path.Combine(root,name),name);await h.Start();
 if(name=="stop_prepare"){await h.Reg.Preparing.Task.WaitAsync(TimeSpan.FromSeconds(8));h.Ws.Cancel("self",h.Id);}
 if(name=="stop_business"){await h.Verify.FreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(8));h.Ws.Cancel("self",h.Id);await Task.Delay(100);Check(h.Ws.IsBusy&&h.View.State=="Running","stop interrupted the active recheck");h.Verify.Release.TrySetResult();}
 if(name=="slow_cleanup"){
  await h.Reg.Cleaning.Task.WaitAsync(TimeSpan.FromSeconds(8));await Until(()=>h.Sql("SELECT code FROM results WHERE line=1")=="SECOND_PASS_OK");Check(h.Ws.IsBusy,"cleanup barrier escaped");h.Reg.Release.TrySetResult();
 }
 await End(h);var v=h.View;var rows=h.Ws.Page("self",h.Id,"all",1,100).Rows;var fresh=h.Verify.Observed.Where(x=>x.Fresh).ToArray();
 Check(v.RowsCommitted==h.Lines&&rows.Count==h.Lines&&h.Sql("SELECT count(*) FROM results")==h.Lines.ToString(),"row uniqueness "+name);
 Check(h.Reg.Deleted.All(id=>id.StartsWith("fresh-")),"original device deleted "+name);
 foreach(var x in fresh)Check(x.Reuse==1&&x.Prepared&&x.HeaderUse==1,"one-use prepared header "+name);
 Check(fresh.Select(x=>x.Device).Distinct().Count()==fresh.Length,"fresh identity repeated "+name);
 if(name=="screen8")Check(v.DeferredTimeoutsQueued==8&&v.DeferredRetriesCompleted==8&&v.DeferredRetriesResolved==8&&v.Counts["PasswordCorrect"]==8&&fresh.Length==8&&h.Sql("SELECT count(*) FROM deferred_retries WHERE state='Completed'")=="8","screen8 failed to enter/recheck");
 else if(name=="cap")Check(v.DeferredTimeoutsQueued==1&&v.DeferredRetriesCompleted==1&&v.DeferredRetriesResolved==0&&rows.Single().TimeoutCount==4&&h.Verify.Calls==4&&fresh.Length==2,"measured timeout cap");
 else if(name=="business_cap")Check(rows.Single().TimeoutCount==3&&h.Verify.Calls==4&&fresh.Length==3,"v16 business-timeout counting parity");
 else if(name=="disabled")Check(v.DeferredTimeoutsQueued==0&&fresh.Length==0&&h.Verify.Calls==1&&rows.Single().Status=="Timeout","explicit disabled queue");
 else if(name=="explicit")Check(v.DeferredTimeoutsQueued==0&&fresh.Length==0&&rows.Single().Status=="PasswordIncorrect","explicit verdict entered queue");
 else if(name=="other_retryable")Check(v.DeferredTimeoutsQueued==1&&v.DeferredRetriesResolved==1&&fresh.Length==2,"recognized recoverable recheck not retried");
 else if(name=="prepare_failure")Check(v.DeferredTimeoutsQueued==1&&v.DeferredRetriesResolved==1&&v.DevicePreparationFailures==1&&rows.Single().TimeoutCount==1&&h.Reg.FreshAttempts==2&&fresh.Length==1,"preparation charged account budget");
 else if(name=="expired_before_send")Check(v.DeferredRetriesResolved==1&&rows.Single().TimeoutCount==1&&fresh.Length==2,"expired no-send charged timeout");
 else if(name=="stop_prepare")Check(v.State=="Cancelled"&&v.DeferredTimeoutsQueued==1&&v.DeferredRetriesCompleted==0&&fresh.Length==0&&h.Sql("SELECT state FROM deferred_retries")=="Pending"&&v.Error.Contains("未复检1行")&&!v.Error.Contains("均已完成"),"stopped preparation fabricated recheck");
 else if(name=="stop_business")Check(v.State=="Cancelled"&&v.DeferredRetriesCompleted==1&&fresh.Length==1&&rows.Single().Status=="PasswordCorrect","active recheck not drained");
 else if(name=="slow_cleanup")Check(rows.Single().BusinessCode=="SECOND_PASS_OK"&&v.RowsRecovered==0,"cleanup lost determined recheck");
 else if(name=="fatal_session")Check(v.State=="Failed"&&rows.Single().BusinessCode=="SECOND_PASS_OK"&&v.DeferredRetriesCompleted==1,"session cleanup lost accepted recheck");
 else if(name=="dynamic_new_batch")Check(v.DeferredRetriesResolved==1&&h.Refills>0&&fresh.Single().Route!=h.Verify.Observed.First().Route,"second phase did not use new supplier batch");
 if(name!="fatal_session"&&!name.StartsWith("stop_"))Check(v.State=="Completed",v.Error);
 if(v.State=="Completed"){
  using var cold=OfflineWorkspace.Create(h.Data);var recovered=cold.Get("self",h.Id);Check(recovered.Counts.OrderBy(x=>x.Key).SequenceEqual(v.Counts.OrderBy(x=>x.Key)),"cold category recovery "+name);
  Check(cold.Page("self",h.Id,"all",1,100).Rows.Select(r=>r.Status).SequenceEqual(rows.Select(r=>r.Status)),"cold result row mismatch "+name);
 }
 Emit(name,new{v.State,v.RowsCommitted,v.DeferredTimeoutsQueued,v.DeferredRetriesCompleted,v.DeferredRetriesResolved,h.Verify.Calls,freshGroups=fresh.Length,v.Error,finalCodes=rows.Select(r=>r.BusinessCode)});
}
Console.WriteLine(JsonSerializer.Serialize(new{allPassed=true,cases=passed,externalRequests=0}));
sealed record Seen(bool Fresh,string Device,string Route,int Reuse,bool Prepared,int HeaderUse);
sealed class Tag(DeviceRegistrationRequest r):IProxyBoundDevice{
 public bool Fresh=r.ForceNewIdentity,Ready;public int HeaderUses;public HashSet<long> Accounts=[];public string ProxyAddress{get;set;}=r.ProxyAddress;public bool PublicHeadersThroughProxy=>r.PublicHeadersThroughProxy;public int ReuseLimit=>r.PublicHeaderReuse;
}
sealed class Registrar(string mode):IDeviceRegistrar{
 public int Attempts,FreshAttempts;public readonly ConcurrentQueue<string> Deleted=[];public TaskCompletionSource Preparing=new(TaskCreationOptions.RunContinuationsAsynchronously),Cleaning=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public async Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest r,CancellationToken t){var n=Interlocked.Increment(ref Attempts);if(r.ForceNewIdentity){var f=Interlocked.Increment(ref FreshAttempts);if(mode=="prepare_failure"&&f==1)throw new TimeoutException("inert preparation failure");if(mode=="stop_prepare"){Preparing.TrySetResult();await Task.Delay(Timeout.Infinite,t);}}return new((r.ForceNewIdentity?"fresh-":"primary-")+n,DateTimeOffset.UtcNow,new Tag(r));}
 public Task RetireAsync(RegisteredDevice d,CancellationToken t)=>Task.CompletedTask;
 public Task MoveProxyAsync(RegisteredDevice d,string address,CancellationToken t){((Tag)d.State!).ProxyAddress=address;return Task.CompletedTask;}
 public async Task DeleteAsync(RegisteredDevice d,CancellationToken t){Deleted.Enqueue(d.Id);if(mode=="slow_cleanup"&&d.Id.StartsWith("fresh-")){Cleaning.TrySetResult();await Release.Task.WaitAsync(t);}}
}
sealed class Verifier(string mode):IAccountVerifier,IAccountVerifierPreparation,IAccountVerifierSessionFactory{
 public int Calls,FreshCalls;int sessions;public readonly ConcurrentQueue<Seen> Observed=[];public readonly TaskCompletionSource FreshEntered=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
 public Task PrepareForAccountAsync(RegisteredDevice? d,RequestStageRunner stages,CancellationToken t){((Tag)d!.State!).Ready=true;return Task.CompletedTask;}
 public bool IsReadyForAccount(RegisteredDevice? d)=>((Tag)d!.State!).Ready;
 public IAccountVerifierSession CreateSession()=>new Session(this,Interlocked.Increment(ref sessions));
 public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken t){Interlocked.Increment(ref Calls);var state=(Tag)r.Device!.State!;if(state.Accounts.Add(r.Record.LineNumber))state.HeaderUses++;Observed.Enqueue(new(state.Fresh,r.Device.Id,r.ProxyAddress,state.ReuseLimit,r.PreparedAdmission&&state.Ready,state.HeaderUses));
  if(state.Fresh){var n=Interlocked.Increment(ref FreshCalls);FreshEntered.TrySetResult();if(mode=="stop_business")await Release.Task.WaitAsync(t);if(mode=="expired_before_send"&&n==1)return new(AccountOutcome.Timeout,Evidence:new(null,"PROXY_LEASE_EXPIRED"),Retryable:true);if(mode=="other_retryable"&&n==1)return new(AccountOutcome.Other,Evidence:new(503,"NET_SERVER"),Retryable:true);if(mode is not("cap" or "business_cap"))return new(AccountOutcome.PasswordCorrect,Evidence:new(200,"SECOND_PASS_OK",IsSimulated:true));}
  if(mode=="explicit")return new(AccountOutcome.PasswordIncorrect,RetireDevice:true,Evidence:new(200,"FIXTURE_EXPLICIT"),Retryable:true);
  var measured=mode!="screen8"&&mode!="business_cap";var code=mode=="screen8"?new[]{"APPLE_TRY_AGAIN","NET_PROXY","APPLE_TRY_AGAIN","APPLE_TRY_AGAIN","NET_PROXY","APPLE_TRY_AGAIN","APPLE_TRY_AGAIN","NET_SERVER"}[(int)r.Record.LineNumber-1]:measured?"NET_TIMEOUT":"APPLE_TRY_AGAIN";
  return new(AccountOutcome.Timeout,Evidence:new(code=="NET_SERVER"?503:200,code,IsSimulated:true){IsTimeout=measured,Stage=0},Retryable:true);
 }
 sealed class Session(Verifier owner,int number):IAccountVerifierSession,IAccountVerifierPreparation{
  public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken t)=>owner.VerifyAsync(r,t);
  public Task PrepareForAccountAsync(RegisteredDevice? d,RequestStageRunner stages,CancellationToken t)=>owner.PrepareForAccountAsync(d,stages,t);
  public bool IsReadyForAccount(RegisteredDevice? d)=>owner.IsReadyForAccount(d);
  public ValueTask DisposeAsync()=>owner.modeIsFatal(number);
 }
 ValueTask modeIsFatal(int number)=>mode=="fatal_session"&&number==2?ValueTask.FromException(new InvalidProgramException("local post-result session cleanup")):ValueTask.CompletedTask;
}
sealed class Harness:IAsyncDisposable{
 public string Data,Id="";public int Lines,Refills;public Registrar Reg;public Verifier Verify;public DataFileWorkspace Ws;readonly string mode,folder;readonly ConcurrentBag<Socks> socks=[];
 public DataFileView View=>Ws.Get("self",Id);
 public Harness(string folder,string mode){this.folder=folder;this.mode=mode;Directory.CreateDirectory(folder);Data=Path.Combine(folder,"data");Reg=new(mode);Verify=new(mode);Ws=new(Data,Reg,Verify);Lines=mode=="screen8"?8:1;}
 public async Task Start(){var file=Path.Combine(folder,"inert.txt");File.WriteAllLines(file,Enumerable.Range(1,Lines).Select(i=>"inert-"+i+"----dummy"));var source=Ws.StartLocal("self",file,true);var a=new Socks();socks.Add(a);var b=new Socks();socks.Add(b);IReadOnlyList<ProxyPoolNode> nodes=[new(){Address=a.Address,ProxyKind=ProxyKind.Socks5},new(){Address=b.Address,ProxyKind=ProxyKind.Socks5}];if(mode=="screen8"){var more=nodes.ToList();for(var i=0;i<6;i++){var extra=new Socks();socks.Add(extra);more.Add(new(){Address=extra.Address,ProxyKind=ProxyKind.Socks5});}nodes=more;}Func<int,CancellationToken,Task<IReadOnlyList<ProxyPoolNode>>>? refill=null;
  if(mode=="dynamic_new_batch"){nodes=[nodes[0]];refill=(n,t)=>{Interlocked.Increment(ref Refills);var s=new Socks();socks.Add(s);return Task.FromResult<IReadOnlyList<ProxyPoolNode>>([new(){Address=s.Address,ProxyKind=ProxyKind.Socks5}]);};}
  var job=Ws.StartSimulation("self",source.Id,new(){Concurrency=1,DelayMs=1,UseDevicePool=true,DeviceMaxUses=100,DeviceCooldownSeconds=0,PublicHeaderReuse=5,UseProxyFlow=true,PublicHeadersThroughProxy=true,ProxyTimeoutSeconds=2,ProxyRetryCount=mode=="cap"?1:0,DeferredTimeoutLimit=mode=="disabled"?0:mode=="business_cap"?3:4,ValidateRowFormat=false,RowDeadlineSeconds=10},nodes,refill);Id=job.Id;await Task.CompletedTask;
 }
 public string Sql(string statement){using var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(Data,View.ResultDirectory,"results.sqlite"),Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());c.Open();using var cmd=c.CreateCommand();cmd.CommandText=statement;return cmd.ExecuteScalar()?.ToString()??"";}
 public async ValueTask DisposeAsync(){Verify.Release.TrySetResult();Reg.Release.TrySetResult();Ws.Dispose();foreach(var s in socks)await s.DisposeAsync();}
}
sealed class Socks:IAsyncDisposable{
 readonly TcpListener listener=new(IPAddress.Loopback,0);readonly CancellationTokenSource stop=new();readonly Task loop;public string Address=>"127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;
 public Socks(){listener.Start();loop=Loop();}
 async Task Loop(){try{while(!stop.IsCancellationRequested){var c=await listener.AcceptTcpClientAsync(stop.Token);_=Serve(c);}}catch(OperationCanceledException){}catch(ObjectDisposedException){}}
 async Task Serve(TcpClient c){using(c){try{var s=c.GetStream();var b=new byte[3];await s.ReadExactlyAsync(b,stop.Token);await s.WriteAsync(new byte[]{5,0},stop.Token);}catch{}}}
 public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await loop;stop.Dispose();}
}
