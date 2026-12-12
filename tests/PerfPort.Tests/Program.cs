using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;
using OfflineFixtures;
using System.Text.Json;

// Perf port checks: bounded read-ahead, native SQLite append parity, encoding hot path,
// terminal diagnostic detachment and ephemeral-history cleanup. Offline fixtures only:
// no proxy API, no account target, no device registration, no external socket.
var passed = new List<string>();
void Check(bool value, string why) { if (!value) throw new Exception(why); }
async Task Test(string name, Func<Task> body) { await body(); passed.Add(name); Console.WriteLine("PASS " + name); }
static string NewFolder(string tag) { var path = Path.Combine(Path.GetTempPath(), tag + "-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
async Task<DataFileView> Finish(DataFileWorkspace lab, string id, int seconds = 90)
{
    var view = lab.Get("self", id); var deadline = DateTime.UtcNow.AddSeconds(seconds);
    while (view.State == "Running" && DateTime.UtcNow < deadline) { await Task.Delay(20); view = lab.Get("self", id); }
    return view;
}

await Test("gateway_mode_parses_the_endpoint_and_never_drops_its_only_entry", () =>
{
    // host:port:user:pass 与 user:pass@host:port 两种写法都要认
    var a=Node.Engine.Apple.AppleGatewaySettings.Parse("us.udealproxy.com:6666:userId-10244-custom-29776-region-any:CbXSOw");
    Check(a is not null,"colon form not parsed");
    Check(a!.HostPort=="us.udealproxy.com:6666","hostPort wrong: "+a.HostPort);
    Check(a.User=="userId-10244-custom-29776-region-any","user wrong: "+a.User);
    Check(a.UserFor("Ab12").EndsWith("-session-Ab12-sessTime-"+a.SessionMinutes+"-switch-0"),"session suffix wrong: "+a.UserFor("Ab12"));
    // 粘性会话：同一会话名 → 同一路由串（同一出口 IP）；换会话才换 IP。
    // Parse 会把账号从 Uri 里剥离到 Credential，所以比较用户名本身。
    var s1=a.RouteForSession("W7").Credential!.UserName;var s2=a.RouteForSession("W7").Credential!.UserName;var s3=a.RouteForSession("W8").Credential!.UserName;
    Check(s1==s2,"sticky session changed within the same name");
    Check(s1!=s3,"a new session did not change the route");
    Check(s1.EndsWith("-session-W7-sessTime-"+a.SessionMinutes+"-switch-0"),"session name not embedded: "+s1);
    Check(a.RouteForConnection().Credential!.UserName==a.UserPerConnection,"per-connection route carries the bare account");
    // 强制换出口：从账号里取出 custom，拼出供应商的 /update 地址（实测调用后同会话立即换 IP）。
    Check(a.CustomId=="29776","custom id not extracted: "+a.CustomId);
    var update=a.UpdateUri("W7");
    Check(update is not null&&update.ToString().Contains("custom=29776")&&update.ToString().Contains("session=W7"),"update uri wrong: "+update);
    Check(Node.Engine.Apple.AppleGatewaySettings.Parse("h:1:u:p")!.UpdateUri("W7") is null,"update uri invented without a custom id");
    // 面板整串（已带 session/sessTime/switch）贴进来也要能用：剥掉后缀后按槽位重建。
    var pasted=Node.Engine.Apple.AppleGatewaySettings.Parse("us.udealproxy.com:6666:userId-10244-custom-29776-region-any-session-YuS3Wl-sessTime-5-switch-0:CbXSOw");
    Check(pasted is not null,"pasted full session string rejected");
    Check(pasted!.BaseUser=="userId-10244-custom-29776-region-any","base user not stripped: "+pasted.BaseUser);
    Check(pasted.UserFor("w10")=="userId-10244-custom-29776-region-any-session-w10-sessTime-"+pasted.EffectiveSessionMinutes+"-switch-0","pasted form did not rebuild: "+pasted.UserFor("w10"));
    Check(pasted.CustomId=="29776","custom id lost from the pasted form");
    Check(pasted.UserFor("w10")==Node.Engine.Apple.AppleGatewaySettings.Parse("us.udealproxy.com:6666:userId-10244-custom-29776-region-any:CbXSOw")!.UserFor("w10"),"pasted and base forms disagree");
    var b=Node.Engine.Apple.AppleGatewaySettings.Parse("u:p@host.example:1080");
    Check(b is not null&&b.HostPort=="host.example:1080"&&b.User=="u","at-form not parsed");
    Check(Node.Engine.Apple.AppleGatewaySettings.Parse("garbage") is null,"garbage accepted");

    // 唯一入口：淘汰/退役/准备失败都不得把它摘掉（否则网关模式会永久空池）
    var pool=new Node.Engine.ExpiringProxyPool(2,60,refillFloor:2,rotateBatches:false,keepSoleEntry:true);
    pool.Merge([new Node.Engine.LiveProxyEntry("us.udealproxy.com:6666",1)],pool.Timestamp);
    var lease=pool.AcquireAsync(CancellationToken.None,waitForRefill:false).AsTask().GetAwaiter().GetResult();
    pool.Evict(lease); pool.ReportPreparationFailure(lease); pool.RetireLowestQuality();
    Check(pool.Snapshot().Available==1,"sole entry dropped: "+pool.Snapshot().Available);
    lease.Dispose();
    Console.WriteLine("{\"gateway_parse\":true,\"sole_entry_kept\":true}");
    return Task.CompletedTask;
});
await Test("category_page_falls_back_to_live_rows_when_the_commit_head_stalls", async () =>
{
    // 计数报"已产生"，结果表只暴露有序提交前缀；一行慢行卡住提交头时，分类页必须回退到实时队列。
    var dir=Path.Combine(Path.GetTempPath(),"headstall-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
    var input=Path.Combine(dir,"rows.txt");
    File.WriteAllText(input,string.Join("\n",Enumerable.Range(1,40).Select(i=>$"u{i}@example.com----p{i}")));
    var workspace=new Node.Engine.DataFileWorkspace(Path.Combine(dir,"data"),new Node.Engine.Verification.MockDeviceRegistrar(),new StallFirstRow());
    var owner=Guid.NewGuid();
    var ready=workspace.StartLocal(owner.ToString("N"),input,true);
    var job=workspace.StartSimulation(owner.ToString("N"),ready.Id,new(){Concurrency=2,DelayMs=1,ValidateRowFormat=false,RowDeadlineSeconds=60,ProxyRetryCount=0,DeferredTimeoutLimit=0});
    await Task.Delay(700);
    var committed=workspace.PageCommitted(owner.ToString("N"),job.Id,"Timeout",1,100);
    var service=new Node.Real.Facade.LocalTaskService(workspace);
    var live=await service.RowsAsync(owner,Guid.Parse(job.Id),new("Timeout",1,100));
    Check(committed.Rows.Count==0,"fixture did not stall the commit head: "+committed.Rows.Count);
    Check(live.Rows.Count>0,"category page did not fall back to the live queue");
    Check(live.LiveCache,"fallback page should be marked as the live cache");
    Console.WriteLine($"{{\"committed\":{committed.Rows.Count},\"live\":{live.Rows.Count}}}");
    workspace.Cancel(owner.ToString("N"),job.Id);
});

await Test("blank_or_missing_endpoints_really_fall_back_inside_getheaders", async () =>
{
    // The helper being correct is not enough: this drives GetHeadersAsync itself with a blank
    // configuration and asserts the fallback list is enumerated and attempted.
    var root=Path.Combine(Path.GetTempPath(),"origins-wiring-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
    var store=new Node.Engine.Apple.AppleDeviceStateStore(root);
    var identity=store.LoadOrCreate("slot-0");identity.AdiPb="AQID";store.Save("slot-0",identity);
    foreach(var configured in new[]{new[]{"","  "},Array.Empty<string>()})
    {
        var settings=new Node.Engine.Apple.AppleVerificationSettings{DeviceDirectory=root,AnisetteOrigins=configured};
        var client=new Node.Engine.Apple.AppleAnisetteClient(settings,store);
        var stages=new Node.Engine.Verification.RequestStageRunner(TimeSpan.FromMilliseconds(250));
        var seen=new List<Node.Engine.Verification.RequestStageObservation>();
        stages.Observer=o=>{lock(seen)seen.Add(o);return ValueTask.CompletedTask;};
        using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var failed=false;
        try{await client.GetHeadersAsync("slot-0",identity,null,cts.Token,stages);}
        catch(InvalidOperationException){failed=true;}
        catch(Node.Engine.Verification.RequestStageTimeoutException){failed=true;}
        catch(OperationCanceledException){failed=true;}
        var attempts=seen.Count(o=>o.Stage=="公共头/get_headers");
        var fallbackLog=seen.Any(o=>o.Stage=="公共头/端点列表回退");
        Check(failed,"blank origins unexpectedly produced headers");
        Check(fallbackLog,"fallback was not traced: "+string.Join(",",seen.Select(o=>o.Stage).Distinct()));
        Check(attempts>=1,"fallback endpoints were never attempted");
    }
    Console.WriteLine("{\"blank_and_empty_fall_back\":true}");
});
await Test("header_endpoints_survive_null_or_blank_entries", () =>
{
    // The task-killing NullReferenceException came from this list: treat missing/blank entries as
    // "use the built-in endpoints" instead of dereferencing them.
    var none=new Node.Engine.Apple.AppleVerificationSettings{DeviceDirectory=Path.GetTempPath(),AnisetteOrigins=null!};
    var usable=none.UsableAnisetteOrigins();
    Check(usable.Length==Node.Engine.Apple.AppleVerificationSettings.DefaultAnisetteOrigins.Length,"null array did not fall back");
    var blank=new Node.Engine.Apple.AppleVerificationSettings{DeviceDirectory=Path.GetTempPath(),AnisetteOrigins=["","  ",null!]};
    Check(blank.UsableAnisetteOrigins().Length==Node.Engine.Apple.AppleVerificationSettings.DefaultAnisetteOrigins.Length,"blank entries did not fall back");
    var mixed=new Node.Engine.Apple.AppleVerificationSettings{DeviceDirectory=Path.GetTempPath(),AnisetteOrigins=[null!,"http://example.invalid"]};
    var kept=mixed.UsableAnisetteOrigins();
    Check(kept.Length==1&&kept[0]=="http://example.invalid","blank entry not dropped: "+string.Join(",",kept));
    Console.WriteLine($"{{\"fallback\":{usable.Length},\"kept\":\"{kept[0]}\"}}");
    return Task.CompletedTask;
});
await Test("long_failure_details_keep_a_summary_and_a_full_sidecar_copy", () =>
{
    // Two-tier logging: summary + id in the trace, untouched (bounded) chain in the sidecar.
    var runner=new Node.Engine.Verification.RequestStageRunner(TimeSpan.FromSeconds(5));
    var seen=new List<Node.Engine.Verification.RequestStageObservation>();
    var details=new Dictionary<string,string>(StringComparer.Ordinal);
    runner.Observer=o=>{lock(seen)seen.Add(o);return ValueTask.CompletedTask;};
    runner.DetailSink=(id,text)=>{lock(details)details[id]=text;};
    // Varied text: a long run of one character is collapsed by the redactor's opaque-token rule.
    var longText=string.Concat(Enumerable.Repeat("step 12 failed: proxy tunnel closed; ",40))+"TAIL-MARKER";
    using(runner.BeginScope(7,2,"198.51.100.9:1080"))
        runner.TraceAsync("公共头/get_headers",longText).AsTask().GetAwaiter().GetResult();
    var observation=seen.Single();
    Check(observation.Truncated,"long detail not flagged truncated");
    Check(observation.ErrorId.Length>0&&observation.Detail.Contains(observation.ErrorId),"summary missing the error id");
    Check(observation.Detail.Contains("truncated="),"summary missing the truncation marker");
    Check(details.ContainsKey(observation.ErrorId)&&details[observation.ErrorId].EndsWith("TAIL-MARKER"),"full detail not stored");
    // Short details stay single-tier.
    runner.TraceAsync("公共头/账号绑定","ok").AsTask().GetAwaiter().GetResult();
    Check(!seen[^1].Truncated&&seen[^1].ErrorId.Length==0,"short detail wrongly marked truncated");
    // Timeout classes are distinguished instead of being lumped together.
    Check(Node.Engine.Verification.RequestStageRunner.Classify(new Node.Engine.Verification.RequestStageTimeoutException("x",TimeSpan.FromSeconds(1),null!))=="stage_budget","stage budget not classified");
    Check(Node.Engine.Verification.RequestStageRunner.Classify(new OperationCanceledException())=="user_cancel","cancel not classified");
    // A caller-supplied short budget must not be reported as a user stop.
    var sliceRunner=new Node.Engine.Verification.RequestStageRunner(TimeSpan.FromSeconds(10));
    Node.Engine.Verification.RequestStageObservation? sliceObservation=null;
    sliceRunner.Observer=o=>{sliceObservation=o;return ValueTask.CompletedTask;};
    using(var slice=new CancellationTokenSource(150))
    {
        try{sliceRunner.RunAsync("公共头/get_headers",async ct=>{await Task.Delay(5000,ct);return true;},slice.Token,"endpoint_slice").GetAwaiter().GetResult();}
        catch(OperationCanceledException){}
    }
    Check(sliceObservation is not null&&sliceObservation.FailureKind=="endpoint_slice",$"slice cancel mislabelled: {sliceObservation?.FailureKind}");
    Check(Node.Engine.Verification.RequestStageRunner.Classify(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.TimedOut))=="connect_timeout","connect timeout not classified");
    Console.WriteLine($"{{\"truncated_marker\":\"{observation.Detail[^24..]}\",\"detail_len\":{details[observation.ErrorId].Length}}}");
    return Task.CompletedTask;
});
await Test("route_timing_reports_milliseconds_not_ticks", () =>
{
    // The window counters hold milliseconds. Dividing them again by Stopwatch.Frequency made every
    // average collapse to 0, which is what slowestExits used to report.
    var previous=new Dictionary<string,long[]>(StringComparer.Ordinal);
    var current=new Dictionary<string,long[]>(StringComparer.Ordinal);
    var metric=Node.Engine.Verification.RouteTiming.Empty();
    for(var i=0;i<4;i++) Node.Engine.Verification.RouteTiming.Record(metric,i==3?5000:1000,i==3);
    current["GSA/init|198.51.100.7:1080"]=metric;
    var first=Node.Engine.Verification.RouteTiming.Collapse(previous,current,5);
    Check(first.Length==1,"no route sample");
    Check(Math.Abs(first[0].AverageMs-2000)<1,$"average not in ms: {first[0].AverageMs}");
    Check(Math.Abs(first[0].MaxMs-5000)<1,$"max not in ms: {first[0].MaxMs}");
    Check(first[0].Count==4&&first[0].Failures==1,"count/failures wrong");
    // A second window only reports the delta.
    Node.Engine.Verification.RouteTiming.Record(metric,300,false);
    var second=Node.Engine.Verification.RouteTiming.Collapse(previous,current,5);
    Check(second.Length==1&&second[0].Count==1&&Math.Abs(second[0].AverageMs-300)<1,$"delta window wrong: {second.Length}/{second.FirstOrDefault()?.Count}/{second.FirstOrDefault()?.AverageMs}");
    // SafeReason keeps the underlying message instead of a bare type name.
    var reason=Node.Engine.Verification.RequestStageRunner.SafeReason(new IOException("SOCKS connect refused",new System.Net.Sockets.SocketException(10061)));
    Check(reason.Contains("SOCKS connect refused")&&(reason.Contains("10061")||reason.Contains("ConnectionRefused")),"SafeReason dropped the message: "+reason);
    Console.WriteLine($"{{\"avg_ms\":{first[0].AverageMs},\"max_ms\":{first[0].MaxMs},\"delta_avg_ms\":{second[0].AverageMs},\"reason\":\"{reason}\"}}");
    return Task.CompletedTask;
});
await Test("debug_snapshots_record_a_detailed_sample_every_ten_seconds", async () =>
{
    var dir=Path.Combine(Path.GetTempPath(),"snapshot-check-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
    var input=Path.Combine(dir,"fixture.txt");
    File.WriteAllText(input,string.Join("\n",Enumerable.Range(1,40).Select(i=>$"u{i}@example.com----p{i}")));
    using var lab=OfflineFixtures.OfflineWorkspace.Create(Path.Combine(dir,"data"));
    var ready=lab.StartLocal("self",input,true);
    var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,UseDevicePool=true,DeviceMaxUses=100,ProxyRetryCount=0,
        ProxyTimeoutSeconds=5,DelayMs=300,ValidateRowFormat=false,RowDeadlineSeconds=60,DebugMode=true});
    var watch=System.Diagnostics.Stopwatch.StartNew();
    string? folder=null;
    while(watch.ElapsedMilliseconds<25000){
        var view=lab.Get("self",job.Id);
        if(view.State!="Running") break;
        if(watch.ElapsedMilliseconds>14000) break;   // enough for one snapshot
        await Task.Delay(200);
    }
    // The job folder is the one containing job.json.
    folder=Directory.GetDirectories(Path.Combine(dir,"data","tasks"),"*",SearchOption.AllDirectories)
        .FirstOrDefault(candidate=>File.Exists(Path.Combine(candidate,"job.json")));
    Check(folder is not null,"task folder missing");
    var path=Path.Combine(folder!,"debug-snapshots.jsonl");
    Check(File.Exists(path),"debug snapshot file missing");
    var lines=File.ReadAllLines(path).Where(line=>line.Length>0).ToArray();
    Check(lines.Length>=1,"no snapshot written in 14s");
    using var document=System.Text.Json.JsonDocument.Parse(lines[0]);
    var root=document.RootElement;
    foreach(var key in new[]{"atSec","inFlight","peakInFlight","device","proxy","stages","slowestExits","activeStages","cpuPercent","workingSetMb"})
        Check(root.TryGetProperty(key,out _),"snapshot missing "+key);
    Check(root.GetProperty("stages").GetArrayLength()>0,"snapshot has no stage deltas");
    Console.WriteLine("{\"snapshots\":"+lines.Length+",\"keys\":\""+string.Join(',',root.EnumerateObject().Select(p=>p.Name))+"\"}");
});
await Test("evicting_a_dead_exit_is_idempotent_and_keeps_peers_alive", async () =>
{
    // EC:-1 retires the exit immediately; another worker already holding it must keep working,
    // and a second report on the same (already removed) entry must not double count.
    var pool=new ExpiringProxyPool(2,600);
    pool.Merge([new LiveProxyEntry("198.51.100.201:9001",1),new LiveProxyEntry("198.51.100.202:9002",2)],pool.Timestamp);
    var first=await pool.AcquireAsync(waitForRefill:false);
    var peer=await pool.AcquireAsync(waitForRefill:false);
    Check(first.Valid&&peer.Valid,"fixture leases invalid");
    var evictedAddress=first.Value.Address;
    pool.Evict(first);
    Check(pool.Snapshot().Evicted==1,"first eviction not counted: "+pool.Snapshot().Evicted);
    pool.Evict(first);
    Check(pool.Snapshot().Evicted==1,"repeated eviction double counted: "+pool.Snapshot().Evicted);
    Check(peer.Valid,"eviction revoked a healthy peer lease");
    var next=await pool.AcquireAsync(waitForRefill:false);
    Check(next.Valid,"pool has no healthy exit left after one eviction");
    Check(!string.Equals(next.Value.Address,evictedAddress,StringComparison.OrdinalIgnoreCase),"acquire returned the evicted exit again");
    Check(pool.Snapshot().Available==1,"available exits after eviction: "+pool.Snapshot().Available);
    Console.WriteLine($"{{\"evicted_once\":true,\"peer_lease_valid\":true,\"remaining_available\":{pool.Snapshot().Available}}}");
    peer.Dispose();next.Dispose();
});
await Test("provider_settings_survive_a_process_restart_on_disk", async () =>
{
    // Same store the host writes on save/close: a brand-new instance must read it back.
    var folder=NewFolder("provider-settings");
    try
    {
        var path=new Node.Real.Facade.ProviderSettingsStore(folder).FilePath;
        var saved=new Node.Real.Facade.ProviderSettings
        {
            SourceUrl="https://provider.example.test/api?num=400",Concurrency=2000,RetryCount=3,TimeoutSeconds=15,
            PublicHeaderReuse=5,DeviceMaxUses=29,LowIpMode=true,LowIpPoolTarget=400,StartRow=0
        };
        new Node.Real.Facade.ProviderSettingsStore(folder).Save(saved);
        Check(File.Exists(path),"settings file was not written: "+path);
        var reloaded=new Node.Real.Facade.ProviderSettingsStore(folder).Load();
        Check(reloaded.SourceUrl==saved.SourceUrl&&reloaded.LowIpPoolTarget==400&&reloaded.PublicHeaderReuse==5,"reloaded settings lost fields");
        Check(!File.Exists(path+".tmp"),"temporary settings file left behind");
        await File.WriteAllTextAsync(path,"{ not json");
        var recovered=new Node.Real.Facade.ProviderSettingsStore(folder).Load();
        Check(recovered.SourceUrl==""&&recovered.Concurrency>0,"corrupt settings must fall back to defaults, not throw");
        Console.WriteLine("{\"settings_file\":\""+Path.GetFileName(path)+"\",\"round_trip\":true,\"corrupt_fallback\":true}");
    }
    finally{Directory.Delete(folder,true);}
});
await Test("start_options_override_the_saved_pool_target_without_a_save", () =>
{
    // The desktop sends the typed value with the start request; saved settings are only the
    // fallback, so editing the box must take effect on the next start without pressing save.
    var facadeType=typeof(Node.Real.Facade.RealTaskFacade);
    var map=facadeType.GetMethod("ToFileRequest",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!;
    var saved=new Node.Real.Facade.ProviderSettings{LowIpMode=true,LowIpPoolTarget=200,DeviceMaxUses=29,PublicHeaderReuse=5};
    FileSimulationRequest Map(Node.Contracts.Ui.SimulationOptions options)
        =>(FileSimulationRequest)map.Invoke(null,new object?[]{options,saved})!;
    var typed=Map(new Node.Contracts.Ui.SimulationOptions(Concurrency:4){LowIpMode=true,LowIpPoolTarget=400});
    Check(typed.LowIpPoolTarget==400,"typed pool target did not reach the engine: "+typed.LowIpPoolTarget);
    var untouched=Map(new Node.Contracts.Ui.SimulationOptions(Concurrency:4));
    Check(untouched.LowIpPoolTarget==200,"missing start override must fall back to the saved 200, got "+untouched.LowIpPoolTarget);
    var multi=Map(new Node.Contracts.Ui.SimulationOptions(Concurrency:6){LowIpMode=false,LowIpPoolTarget=400});
    Check(!multi.LowIpMode&&multi.LowIpPoolTarget==400,"multi-IP mode must still carry the value for display");
    // The same applies to the other four knobs: a typed value must not need a save.
    var tuned=Map(new Node.Contracts.Ui.SimulationOptions(Concurrency:4){TimeoutSeconds=25,Retries=3,HeaderUses=20,DeviceUses=99999});
    Check(tuned.ProxyTimeoutSeconds==25&&tuned.ProxyRetryCount==3&&tuned.PublicHeaderReuse==20&&tuned.DeviceMaxUses==99999,
        $"typed timeout/retries/headerUses/deviceUses dropped: {tuned.ProxyTimeoutSeconds}/{tuned.ProxyRetryCount}/{tuned.PublicHeaderReuse}/{tuned.DeviceMaxUses}");
    var savedOnly=Map(new Node.Contracts.Ui.SimulationOptions(Concurrency:4));
    Check(savedOnly.ProxyTimeoutSeconds==saved.TimeoutSeconds&&savedOnly.ProxyRetryCount==saved.RetryCount,
        "missing overrides must fall back to the saved settings");
    // rowDeadlineSeconds is derived from the effective stage timeout; 25s must not look like 15s.
    Check(tuned.ProxyTimeoutSeconds*(tuned.ProxyRetryCount+2)*2==250,"deadline formula expectation changed");
    Console.WriteLine("{\"typed_target\":400,\"saved_fallback\":200,\"start_override\":true}");
    return Task.CompletedTask;
});
await Test("low_ip_pool_target_is_configurable_and_defaults_to_200", async () =>
{
    // Only the pool target projection is asserted here: proxy flow needs real SOCKS5
    // entries, and these fixtures are documentation addresses that never answer.
    var nodes=Enumerable.Range(1,500).Select(i=>new ProxyPoolNode{Address=$"127.0.0.1:{i}",ProxyKind=ProxyKind.Socks5}).ToArray();
    async Task<DataFileView> Start(string tag,int? target,bool lowIp,int concurrency)
    {
        var folder=NewFolder("perfport-pooltarget-"+tag);
        var input=Path.Combine(folder,"synthetic.txt");
        await File.WriteAllLinesAsync(input,Enumerable.Range(1,4).Select(i=>$"fixture{i}@example.invalid----synthetic-only"));
        var lab=OfflineWorkspace.Create(Path.Combine(folder,"data"));
        try
        {
            var source=lab.StartLocal("self",input,true);
            var view=lab.StartSimulation("self",source.Id,new(){Concurrency=concurrency,DelayMs=1,UseProxyFlow=true,LowIpMode=lowIp,LowIpPoolTarget=target??0},nodes);
            return view;
        }
        finally{await lab.DisposeAsync();Directory.Delete(folder,true);}
    }
    var custom=await Start("custom",400,true,4);
    Check(custom.ProxyPoolTarget==400,"explicit low-IP pool target not honoured: "+custom.ProxyPoolTarget);
    var fallback=await Start("default",null,true,4);
    Check(fallback.ProxyPoolTarget==FileSimulationRequest.DefaultLowIpPoolTarget,"default pool target changed: "+fallback.ProxyPoolTarget);
    var multi=await Start("multi",400,false,6);
    Check(multi.ProxyPoolTarget==6,"multi-IP mode must target concurrency, got "+multi.ProxyPoolTarget);
    using(var lab=OfflineWorkspace.Create(Path.Combine(NewFolder("perfport-pooltarget-bad"),"data")))
    {
        var folder=NewFolder("perfport-pooltarget-badfile");
        var input=Path.Combine(folder,"synthetic.txt");
        await File.WriteAllLinesAsync(input,Enumerable.Range(1,2).Select(i=>$"fixture{i}@example.invalid----synthetic-only"));
        var source=lab.StartLocal("self",input,true);
        var rejected=false;
        try{lab.StartSimulation("self",source.Id,new(){Concurrency=2,UseProxyFlow=true,LowIpMode=true,LowIpPoolTarget=9000},nodes);}
        catch(ArgumentException){rejected=true;}
        Check(rejected,"out-of-range pool target was accepted");
        Directory.Delete(folder,true);
    }
    Console.WriteLine("{\"pool_target_custom\":400,\"pool_target_default\":200,\"multi_ip_targets_concurrency\":true,\"range_enforced\":true}");
});
await Test("explicit_read_window_limits_without_changing_legacy_default", () => { ReadAheadWindowChecks.Run(); return Task.CompletedTask; });
await Test("native_sqlite_all_columns_nulls_unicode_constraints_and_rollback_match_managed", () => { SqliteWriterParityChecks.Run(); return Task.CompletedTask; });
await Test("encoding_probe_and_legacy_roundtrip_regression", () => { EncodingRegressionChecks.Run(); return Task.CompletedTask; });
await Test("rows_claimed_worker_slots_and_stage_budget_are_visible_while_running", async () =>
{
    var folder = NewFolder("perfport-live");
    try
    {
        var input = Path.Combine(folder, "synthetic.txt");
        await File.WriteAllLinesAsync(input, Enumerable.Range(1, 4000).Select(i => $"fixture{i}@example.invalid----synthetic-only"));
        using var lab = OfflineWorkspace.Create(Path.Combine(folder, "data"));
        var source = lab.StartLocal("self", input, true);
        var started = lab.StartSimulation("self", source.Id, new() { Concurrency = 8, DelayMs = 10, ValidateRowFormat = false });
        var live = new StallWorkSnapshot(); var claimed = 0L; var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var view = lab.Get("self", started.Id);
            var snapshot = lab.CaptureStallSnapshot("self", started.Id);
            if (snapshot.WorkerRequests.Count > 0 && snapshot.RowsClaimed > 0 && snapshot.StageBudgetMs > 0) { live = snapshot; claimed = snapshot.RowsClaimed; break; }
            if (view.State != "Running") break;
            await Task.Delay(5);
        }
        Check(claimed > 0, "RowsClaimed never reported a claimed slot while rows were being validated");
        Check(live.WorkerRequests.Any(x => x.WorkerSlot >= 0), "Worker slot was not attributed to the active request");
        Check(live.WorkerRequests.All(x => x.BudgetMs > 0 && x.Row > 0), "Worker request sample lost row/budget attribution");
        Check(live.StageBudgetMs > 0, "Stage budget was not projected into the stall snapshot");
        var finished = await Finish(lab, started.Id);
        Check(finished.State == "Completed", "Task did not complete: " + finished.State + " " + finished.Error);
        Check(finished.RowsClaimed == finished.RowsFinished, "RowsClaimed " + finished.RowsClaimed + " != RowsFinished " + finished.RowsFinished);
    }
    finally { Directory.Delete(folder, true); }
});
await Test("completed_diagnostics_detach_live_pipeline_context", async () =>
{
    var folder = NewFolder("perfport-detach");
    try
    {
        var input = Path.Combine(folder, "synthetic.txt");
        await File.WriteAllLinesAsync(input, Enumerable.Range(1, 2000).Select(i => $"fixture{i}@example.invalid----synthetic-only"));
        using var lab = OfflineWorkspace.Create(Path.Combine(folder, "data"));
        var source = lab.StartLocal("self", input, true);
        var started = lab.StartSimulation("self", source.Id, new() { Concurrency = 16, DelayMs = 1, ValidateRowFormat = false });
        var finished = await Finish(lab, started.Id);
        Check(finished.State == "Completed", "Task did not complete: " + finished.State + " " + finished.Error);
        const System.Reflection.BindingFlags Flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var jobs = (System.Collections.IDictionary)typeof(DataFileWorkspace).GetField("jobs", Flags)!.GetValue(lab)!;
        var job = jobs["self:" + started.Id]!;
        if (job.GetType().GetField("Runner", Flags)!.GetValue(job) is Task runner) await runner;
        var projected = (Delegate?)job.GetType().GetField("StallOrderedCounters", Flags)!.GetValue(job);
        Check(projected?.Target is not null, "Terminal diagnostic projection was dropped instead of frozen");
        var fields = projected!.Target!.GetType().GetFields(Flags);
        Check(fields.Length == 1 && fields[0].FieldType == typeof(OrderedCommitSample), "Completed projection still captures the live pipeline");
        Check(typeof(DataFileWorkspace).GetField("sidebandCapture", Flags)!.GetValue(lab) is null, "Completed sideband still retains the pipeline");
        Check(job.GetType().GetField("StallDequeued", Flags)!.GetValue(job) is null, "Claimed-row projection still retains the row loop");
        var terminal = lab.CaptureStallSnapshot("self", started.Id);
        Check(terminal.OrderedCommit is not null, "Small terminal diagnostic snapshot was lost");
        Check(terminal.OrderedCommit!.ActualRowsWritten >= finished.RowsCommitted, "Terminal snapshot does not describe the written prefix");
    }
    finally { Directory.Delete(folder, true); }
});
await Test("worker_session_owns_one_public_header_client_per_route", () => { HeaderTransportChecks.RunSessionClient(); return Task.CompletedTask; });
await Test("owner_supplied_transport_is_reused_for_refresh_and_replay", HeaderTransportChecks.RunTransportReuseAsync);
await Test("registration_and_route_rotation_use_the_worker_owned_clients", HeaderRegistrationTransportChecks.Run);
await Test("device_slots_survive_finish_and_stop_so_the_next_task_reuses_them", DeviceReuseAcrossTasksChecks.Run);
await Test("abandoned_device_pool_returns_its_slots_before_the_next_task", DeviceReuseAcrossTasksChecks.RunAbandonedPool);
await Test("device_identities_survive_a_process_restart", DeviceReuseAcrossTasksChecks.RunAcrossRestart);
await Test("dead_pooled_connection_replays_get_headers_once_on_a_fresh_connection", HeaderRetryChecks.Run);
await Test("ephemeral_history_cleanup_preserves_persistent_history_and_dispose_is_idempotent", HistoryCleanupChecks.Run);
Console.WriteLine(JsonSerializer.Serialize(new { allPassed = true, cases = passed.Count, network = "none" }));

/// <summary>第 1 行故意慢，卡住有序提交头，其余行立刻产生超时结果。</summary>
sealed class StallFirstRow:Node.Engine.Verification.IAccountVerifier
{
    public async Task<Node.Engine.Verification.AccountVerificationResult> VerifyAsync(Node.Engine.Verification.AccountVerificationRequest request,CancellationToken token)
    {
        if(request.Record.LineNumber==1)await Task.Delay(6000,token);
        await Task.Delay(1,token);
        return new(Node.Engine.Verification.AccountOutcome.Timeout,Evidence:new Node.Engine.Verification.VerificationEvidence(null,"NET_TIMEOUT"){IsTimeout=true});
    }
}
