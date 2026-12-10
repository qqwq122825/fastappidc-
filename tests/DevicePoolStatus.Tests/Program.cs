using OfflineFixtures;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
using Node.Host;

var checks=new List<object>();var cache=new DevicePoolSnapshotCache(staleAfterMs:100);var clock=Stopwatch.StartNew();var unknown=cache.Read();Check(unknown.HasSnapshot==false&&unknown.SnapshotState=="NotPublished"&&clock.ElapsedMilliseconds<250,"unpublished inventory blocked or claimed zero");checks.Add(new{check="unknown_without_source_worker_or_io",passed=true});
await Task.WhenAll(Enumerable.Range(0,1000).Select(_=>Task.Run(()=>Check(cache.Read().HasSnapshot==false,"read invented state"))));Check(typeof(DevicePoolSnapshotCache).GetFields(BindingFlags.Instance|BindingFlags.NonPublic).All(f=>f.FieldType!=typeof(Thread)&&f.FieldType!=typeof(Task)),"display cache owns a poller");checks.Add(new{check="1000_reads_no_refresh_worker_or_provider",passed=true});
cache.Publish(new(){TotalDevices=50,IdleDevices=35,LeasedDevices=10,RegisteringDevices=5});var initial=cache.Read();Check(initial is {HasSnapshot:true,TotalDevices:50,SnapshotScope:"TaskRuntime"}&&initial.SnapshotUtc is not null,"runtime snapshot incorrect");await Task.Delay(130);var stale=cache.Read();Check(stale.TotalDevices==50&&stale.SnapshotStale&&stale.SnapshotUtc==initial.SnapshotUtc,"stale snapshot erased values or reset age");cache.Publish(new(){TotalDevices=80});Check(cache.Read().TotalDevices==80&&initial.TotalDevices==50,"snapshot publication mutated prior value");checks.Add(new{check="immutable_counts_and_stale_age_without_refresh",passed=true});
var dir=Path.Combine(Path.GetTempPath(),"pool-display-v15-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var registrar=new ForbiddenInventory();using var lab=OfflineWorkspace.Create(dir,registrar);var sync=typeof(DataFileWorkspace).GetField("sync",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(lab)!;using var entered=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
var holder=Task.Factory.StartNew(()=>{lock(sync){entered.Set();release.Wait(TimeSpan.FromSeconds(8));}},CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);Check(await Task.Run(()=>entered.Wait(2000)),"workspace holder not reached");
var builder=WebApplication.CreateSlimBuilder();builder.Logging.ClearProviders();builder.WebHost.UseUrls("http://127.0.0.1:0");await using var app=builder.Build();DevicePoolSnapshotEndpoints.Map(app,lab.DevicePoolDisplay);await app.StartAsync();var url=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var http=new HttpClient(){BaseAddress=new Uri(url),Timeout=TimeSpan.FromSeconds(3)};
try
{
 clock.Restart();var before=await http.GetFromJsonAsync<DevicePoolStatus>("/devices/pool");Check(before?.HasSnapshot==false&&clock.ElapsedMilliseconds<1000&&registrar.InventoryCalls==0,"HTTP status acquired workspace/provider lock");
 lab.DevicePoolDisplay.Publish(new(){TotalDevices=50,IdleDevices=35,LeasedDevices=10});var value=await http.GetFromJsonAsync<DevicePoolStatus>("/devices/pool");Check(value?.TotalDevices==50&&registrar.InventoryCalls==0,"HTTP route touched inventory or lost cached values");
 checks.Add(new{check="actual_route_works_under_workspace_lock_without_inventory",inventoryCalls=registrar.InventoryCalls,passed=true});
}
finally{release.Set();await holder;}
var native=DevicePoolStatusText.Format(new(){TotalDevices=50,IdleDevices=35,LeasedDevices=10,RegisteringDevices=5,HasSnapshot=true,SnapshotAgeMs=1000},3000,localAgeMs:5000,requestFailed:true);Check(native.Contains("50")&&native.Contains("刷新失败，保留上次状态")&&native.Contains("6.0 秒前"),"optional native fallback lost values/age");Check(!DevicePoolStatusText.Format(new(){HasSnapshot=false},3000).Contains("当前设备池 0"),"unknown rendered as zero");checks.Add(new{check="optional_fallback_retains_counts_and_marks_age",passed=true});
// Exercise the real publisher once, reusing the pool snapshot already gathered by
// existing task publication; no global inventory reads may be introduced.
var file=Path.Combine(dir,"input.txt");File.WriteAllLines(file,Enumerable.Range(1,4).Select(i=>$"fixture{i}----mock"));using(var actual=OfflineWorkspace.Create(Path.Combine(dir,"actual")))
{
 var ready=actual.StartLocal("self",file,true);var job=actual.StartSimulation("self",ready.Id,new(){Concurrency=2,UseDevicePool=true,DeviceMaxUses=100,DelayMs=1,ValidateRowFormat=false});
 await Until(()=>actual.Get("self",job.Id).State!="Running");Check(actual.Get("self",job.Id).RowsCommitted==4,"runtime display changed outcomes");var published=actual.DevicePoolDisplay.Read();Check(published.HasSnapshot==true&&published.SnapshotScope=="TaskRuntime","existing task publisher did not publish its counters");
 checks.Add(new{check="existing_task_publication_updates_ram_without_new_inventory",rows=4,passed=true});
}
var rateView=new DataFileView{Mode="LocalMock_AccountPassword_NoNetwork",State="Running",TotalRows=1000000,RowsFinished=719153,RowsCommitted=564201,RowsPerSecond=900};
Check(TaskRateText.Format(rateView)=="324万条/小时 · 预计剩余 00:05:13","compact native rate/ETA mismatch");
Check(TaskRateText.Format(rateView with{TotalRows=0}).EndsWith("统计中")&&TaskRateText.Format(rateView with{Paused=true}).EndsWith("暂停中")&&TaskRateText.Format(rateView with{State="Completed"}).EndsWith("已完成"),"native remaining states incorrect");
checks.Add(new{check="compact_rate_and_remaining_native_text",passed=true});
await app.StopAsync();var text=JsonSerializer.Serialize(new{allPassed=true,cases=checks,externalRequests=0},new JsonSerializerOptions{WriteIndented=true});if(args.Length>0)File.WriteAllText(args[0],text);Console.WriteLine(text);
void Check(bool condition,string message){if(!condition)throw new Exception(message);}
async Task Until(Func<bool> f){var watch=Stopwatch.StartNew();while(!f()){if(watch.ElapsedMilliseconds>6000)throw new TimeoutException("fixture condition");await Task.Delay(10);}}
sealed class ForbiddenInventory:IDeviceRegistrar,IDeviceInventorySource
{
 public int InventoryCalls;public DeviceInventorySnapshot Inventory(){Interlocked.Increment(ref InventoryCalls);throw new IOException("display must not read disk/provider");}
 public Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request,CancellationToken token)=>throw new InvalidOperationException();
 public Task RetireAsync(RegisteredDevice device,CancellationToken token)=>Task.CompletedTask;
}
