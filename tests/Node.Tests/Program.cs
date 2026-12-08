using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Node.Contracts;
using Node.Engine;
using Node.Probes;

var tests = new List<(string Name, Func<Task> Run)>
{
    ("Build identity uses PE version, UTC+8 build date and real source revision, not r18 text",()=>RunSync(()=>
    {
        var health=new HealthInfo();Equal(HealthInfo.CurrentVersion,health.Version,"runtime version");
        True(Version.TryParse(health.Version,out var version)&&version.Major==2026,"real PE version");
        True(DateOnly.TryParseExact(health.BuildDate,"yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture,System.Globalization.DateTimeStyles.None,out _),"recorded build date");
        True(health.CommitId=="UNKNOWN"||health.CommitId.Length==7&&health.CommitId.All(Uri.IsHexDigit),"Git source revision, or UNKNOWN in a build without VCS metadata");
        True(health.BuildId.Contains("v"+health.Version)&&health.BuildId.Contains(health.CommitId)&&!health.BuildId.Contains("r18"),"display identity");
    })),
    ("Account/password TXT exports all205 and filtered rows without metadata, normalizes delimiter", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-export-format-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"synthetic.txt");
        var lines=Enumerable.Range(0,205).Select(i=>$"fixture{i}@example.test{(i%2==0?"----":"---")}MockOnly{i}---后缀 ").ToArray();await File.WriteAllTextAsync(path,"\uFEFF"+string.Join('\n',lines));var original=await File.ReadAllBytesAsync(path);
        using var lab=new DataFileWorkspace(Path.Combine(dir,"data"));var ready=lab.StartLocal("self",path,true);var job=await WaitFile(lab,"self",lab.StartSimulation("self",ready.Id,new(){Concurrency=4,DelayMs=1,ValidateRowFormat=false,Seed=20261201}).Id);
        async Task<FileExportView> Export(string category)
        {
            var item=lab.StartExport("self",job.Id,category,"accountPassword");var end=DateTime.UtcNow.AddSeconds(10);while(item.State=="Running"){True(DateTime.UtcNow<end,"export bounded");await Task.Delay(10);item=lab.GetExport("self",item.Id);}Equal("Completed",item.State,"export completed");return item;
        }
        var all=await Export("all");var output=await File.ReadAllTextAsync(lab.ExportDownloadPath("self",all.Id));var expected=string.Concat(Enumerable.Range(0,205).Select(i=>$"fixture{i}@example.test----MockOnly{i}---后缀 \r\n"));Equal(expected,output,"all pages, no BOM/headers/status; password whitespace preserved");Equal("accountPassword",all.Format,"format persisted");True(all.Name.EndsWith(".txt")&&all.Name.Contains("账号密码"),"TXT filename");Equal(205L,all.RowsWritten,"exact row count");
        var filtered=await Export("PasswordCorrect");var chosen=Enumerable.Range(1,205).Where(line=>DataFileWorkspace.MockOutcome(line,20261201,20)=="PasswordCorrect").Select(line=>$"fixture{line-1}@example.test----MockOnly{line-1}---后缀 \r\n");Equal(string.Concat(chosen),await File.ReadAllTextAsync(lab.ExportDownloadPath("self",filtered.Id)),"filter from persisted row indexes not rendered page");var after=await File.ReadAllBytesAsync(path);True(original.SequenceEqual(after),"original unchanged");
    }),
    ("Start position0 means first account;100 means physical account100", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-start-row-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"rows.txt");
        await File.WriteAllLinesAsync(path,Enumerable.Range(1,105).Select(i=>$"account{i}----MockOnly"));using var lab=new DataFileWorkspace(Path.Combine(dir,"data"));
        var first=lab.StartLocal("self",path,true);var fromZero=await WaitFile(lab,"self",lab.StartSimulation("self",first.Id,new(){StartRow=0,Concurrency=4,DelayMs=1,ValidateRowFormat=false}).Id);
        Equal(105L,fromZero.RowsCommitted,"zero starts at first");Equal(1L,lab.Page("self",fromZero.Id,"all",1,100).Rows[0].LineNumber,"zero first physical row");
        var second=lab.StartLocal("self",path,true);var fromHundred=await WaitFile(lab,"self",lab.StartSimulation("self",second.Id,new(){StartRow=100,Concurrency=99,DelayMs=1,ValidateRowFormat=false}).Id);
        Equal(6,fromHundred.Concurrency,"concurrency automatically drops to remaining accounts");Equal(6L,fromHundred.RowsCommitted,"100 through105 inclusive");var rows=lab.Page("self",fromHundred.Id,"all",1,100).Rows;Equal(100L,rows[0].LineNumber,"starts at physical100");Equal(105L,rows[^1].LineNumber,"ends at physical105");
        var shortPath=Path.Combine(dir,"short.txt");await File.WriteAllLinesAsync(shortPath,Enumerable.Range(1,5).Select(i=>$"short{i}----MockOnly"));var shortReady=lab.StartLocal("self",shortPath,true);var beyond=await WaitFile(lab,"self",lab.StartSimulation("self",shortReady.Id,new(){StartRow=12,Concurrency=20,DelayMs=1,ValidateRowFormat=false}).Id);
        Equal("Failed",beyond.State,"start beyond EOF is a visible failure, not an empty completion");True(beyond.Error.Contains("第 12")&&beyond.Error.Contains("总数 5")&&beyond.Error.Contains("1–5"),"operator gets the exact valid range: "+beyond.Error);var rangeLog=File.ReadAllText(Path.Combine(Path.Combine(dir,"data"),beyond.ResultDirectory,"errors.txt"));True(rangeLog.Contains("TaskFailure/SourceReader")&&rangeLog.Contains("InvalidOperationException")&&rangeLog.Contains("第 12"),"a failed task records the exact non-fatal input failure even with debug off");
    }),
    ("Empty physical lines are auto-skipped and never classified as Other", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-empty-skip-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"rows.txt");
        await File.WriteAllTextAsync(path,"first@example.test----MockOnly\n\nsecond@example.test----MockOnly");
        using var lab=new DataFileWorkspace(Path.Combine(dir,"data"));var ready=lab.StartLocal("self",path,true);
        var final=await WaitFile(lab,"self",lab.StartSimulation("self",ready.Id,new(){Concurrency=3,DelayMs=1,ValidateRowFormat=true,SuccessPercent=100}).Id);
        Equal("Completed",final.State,"task completes around an empty physical line");Equal(3L,final.RowsCommitted,"ordered physical line checkpoints remain exact");
        Equal(2L,final.Counts["PasswordCorrect"],"only non-empty accounts are verified");Equal(1L,final.Counts["Skipped"],"empty line is auto-skipped");Equal(0L,final.AccountsSkipped,"empty line is not a successful-account skip");Equal(0L,final.Counts["Other"],"empty line never enters Other");
        var rows=lab.Page("self",final.Id,"all",1,100).Rows;var blank=rows.Single(x=>x.LineNumber==2);Equal("Skipped",blank.Status,"blank row status");True(blank.Reason.Contains("自动跳过"),"visible skip reason");True(string.IsNullOrEmpty(blank.DeviceId)&&string.IsNullOrEmpty(blank.ProxyAddress),"blank row has no device/proxy snapshot");
    }),
    ("Crash recovery exports committed SQLite rows into one all-category ZIP without source TXT", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-crash-recovery-"+Guid.NewGuid().ToString("N"));var data=Path.Combine(dir,"data");Directory.CreateDirectory(dir);var source=Path.Combine(dir,"rows.txt");
        await File.WriteAllTextAsync(source,"same@example.test----one\nsame@example.test----two\nother@example.test----three\n");string taskFolder;
        using(var lab=new DataFileWorkspace(data))
        {
            var ready=lab.StartLocal("self",source,true);var done=await WaitFile(lab,"self",lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1,SkipAfterAccountSuccess=true,SuccessPercent=100}).Id);
            Equal(1L,done.AccountsSkipped,"only duplicate successful account counted");taskFolder=Path.Combine(data,done.ResultDirectory);
        }
        File.Delete(source);var recovered=await CrashRecoveryExporter.ExportTaskAsync(data,taskFolder);Equal(3L,recovered.Rows,"all committed rows recovered without original source");True(File.Exists(recovered.ZipPath),"recovery ZIP published atomically");
        using var zip=ZipFile.OpenRead(recovered.ZipPath);True(zip.Entries.Any(x=>x.FullName.StartsWith("全部数据_业务详情",StringComparison.Ordinal)),"all-row details included");True(zip.Entries.Any(x=>x.FullName.Contains("密码正确",StringComparison.Ordinal)),"correct category included");True(zip.Entries.Any(x=>x.FullName.Contains("已跳过",StringComparison.Ordinal)),"successful-account skipped category included");True(!File.Exists(recovered.ZipPath+".partial"),"no partial published");
    }),
    ("Malformed selected account export fails without publishing misleading TXT", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-export-invalid-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"synthetic.txt");await File.WriteAllTextAsync(path,"fixture----MockOnly\ninvalid line");using var lab=new DataFileWorkspace(Path.Combine(dir,"data"));var ready=lab.StartLocal("self",path,true);var job=await WaitFile(lab,"self",lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1,ValidateRowFormat=false}).Id);var export=lab.StartExport("self",job.Id,"all","accountPassword");var end=DateTime.UtcNow.AddSeconds(10);while(export.State=="Running"){True(DateTime.UtcNow<end,"invalid export bounded");await Task.Delay(10);export=lab.GetExport("self",export.Id);}Equal("Failed",export.State,"invalid row not fabricated/skipped");True(export.Error.Contains("第2行"),"safe line-number cause, not credentials");Throws<InvalidOperationException>(()=>lab.ExportDownloadPath("self",export.Id));Throws<ArgumentException>(()=>lab.StartExport("self",job.Id,"all","unknown"));
    }),
    ("Running task pauses admission, drains claimed work, resumes and terminates without source loss", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-pause-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"external.txt");await File.WriteAllTextAsync(path,string.Join('\n',Enumerable.Repeat("fixture----MockOnly",100)));var before=await File.ReadAllBytesAsync(path);using var lab=new DataFileWorkspace(Path.Combine(dir,"data"));var ready=lab.StartLocal("self",path,true);var task=lab.StartSimulation("self",ready.Id,new(){Concurrency=2,DelayMs=60,ValidateRowFormat=false});await Task.Delay(150);True(lab.Pause("self",task.Id,true).Paused,"pause acknowledged");await Task.Delay(850);var paused=lab.Get("self",task.Id);True(paused.Paused,"pause remains active while already claimed work drains");True((await File.ReadAllBytesAsync(path)).SequenceEqual(before),"pause never rewrites the source");True(!lab.Pause("self",task.Id,false).Paused,"resume acknowledged");await Task.Delay(650);True(lab.Get("self",task.Id).RowsCommitted>=paused.RowsCommitted,"resume never loses drained results");lab.Pause("self",task.Id,true);lab.Cancel("self",task.Id);var ended=await WaitFile(lab,"self",task.Id);Equal("Cancelled",ended.State,"terminate while paused completes");True(!ended.Paused,"terminal no longer paused");Throws<InvalidOperationException>(()=>lab.Pause("self",task.Id,false));var folder=Path.Combine(dir,"data",ended.ResultDirectory);True(Directory.Exists(folder),"task folder stays on disk for the database");True(Directory.Exists(Path.Combine(folder,"results.sqlite"))||File.Exists(Path.Combine(folder,"results.sqlite")),"results database kept");var after=await File.ReadAllBytesAsync(path);True(before.SequenceEqual(after),"source exact after the task ended");
    }),
    ("Confirmed data cleanup empties cache/history, rejects active work, preserves source", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-clear-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"external.txt");await File.WriteAllTextAsync(path,"fixture----MockOnly\n");var original=await File.ReadAllBytesAsync(path);var store=Path.Combine(dir,"data");using var lab=new DataFileWorkspace(store);
        var ready=lab.StartLocal("self",path,true);var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=2000,ValidateRowFormat=false});
        Throws<InvalidOperationException>(()=>lab.ClearData());True(lab.Get("self",ready.Id) is not null,"busy clear leaves the task state");lab.Cancel("self",job.Id);await WaitFile(lab,"self",job.Id);
        Throws<InvalidOperationException>(()=>lab.StartSimulation("self",job.Id,new(){Concurrency=1,DelayMs=1}));True(lab.Get("self",job.Id).ResultDirectory.StartsWith("tasks"),"task time folder metadata");
        lab.CreateUpload("self",new(){Name="partial.txt",Size=100});lab.ClearData();True(!Directory.EnumerateFileSystemEntries(Path.Combine(store,"tasks")).Any(),"time folders cleared");Equal(0,Node.Engine.TaskDatabaseInspector.List(store).Count,"no task databases remain");True(lab.Current("self") is null,"no stale current pointer");True(!Directory.EnumerateFileSystemEntries(Path.Combine(store,"file-cache")).Any(),"cache empty");var after=await File.ReadAllBytesAsync(path);True(original.SequenceEqual(after),"external source exact");using var reopened=new DataFileWorkspace(store);True(reopened.Current("self") is null,"restart shows no previous task");var next=reopened.StartLocal("self",path,true);Equal("Ready",next.State,"workspace remains usable");
    }),
    ("Synthetic account outcomes never invent network timeouts", () => RunSync(() =>
    {
        var seen=new HashSet<string>();
        foreach(var percent in new[]{0,20,100})
        foreach(var seed in new[]{0,20261201,-1})
        for(var row=1;row<=5000;row++)
        {
            var outcome=DataFileWorkspace.MockOutcome(row,seed,percent);
            True(outcome!="Timeout","timeouts must come from a real connection budget");
            Equal(DataFileWorkspace.MockCorrect(row,seed,percent),outcome=="PasswordCorrect","success threshold unchanged");
            seen.Add(outcome);
        }
        True(new[]{"PasswordCorrect","PasswordIncorrect","NotActivated","Locked","TwoFactor","NotExists","Other"}.All(seen.Contains),"all seven synthetic groups remain");
    })),
    ("TTL60 leases expire, small pools share2000 leases and quality failures cool without deletion", async () =>
    {
        var time=new PoolTestClock();var pool=new ExpiringProxyPool(1000,60,time);var batch=Enumerable.Range(1,1000).Select(i=>new LiveProxyEntry($"192.0.2.1:{i}",i)).ToArray();pool.Merge(batch,pool.Timestamp);
        var leases=new List<ExpiringProxyPool.Lease>();for(var i=0;i<2000;i++)leases.Add(await pool.AcquireAsync());True(leases.GroupBy(l=>l.Value.CatalogId).All(g=>g.Count()==2),"least-used2per entry, no exclusive IP cap");True(!pool.NeedsRefill,"full fresh pool");time.Advance(TimeSpan.FromSeconds(50));True(pool.NeedsRefill,"one-second loop can prefetch approaching expiry");time.Advance(TimeSpan.FromSeconds(10));Equal(1000,pool.Snapshot().Expired,"all expire at60");True(leases.All(l=>!l.Valid),"expired leases cannot start new connections");await ThrowsAsync<IOException>(async()=>{using var unused=await pool.AcquireAsync(default,false);});foreach(var lease in leases)lease.Dispose();
        var small=new ExpiringProxyPool(2,60,time);small.Merge(batch.Take(2).ToArray(),small.Timestamp);using var bad=await small.AcquireAsync();using var sharedBad=await small.AcquireAsync(excludeAddress:batch[1].Address);small.Evict(bad);True(sharedBad.Valid&&sharedBad.CanStartAccount,"local fault deletion must not revoke a healthy peer");small.Merge(batch.Take(2).ToArray(),small.Timestamp);using var next=await small.AcquireAsync();True(next.Value.Address!=bad.Value.Address,"healthy older ready entry remains selectable");Equal(1,small.Snapshot().Evicted,"failure eviction counted");Equal(2,small.Snapshot().Available,"provider may reimport locally deleted endpoint; no fault blacklist");using(var reimported=await small.AcquireAsync(excludeAddress:batch[1].Address))True(reimported.CanStartAccount&&reimported.Value.Address==bad.Value.Address,"new same-address record allowed independently of failed old lease");time.Advance(TimeSpan.FromSeconds(60));small.Merge(batch.Take(1).ToArray(),small.Timestamp);Equal(1,small.Snapshot().Available,"new import after old TTL remains usable");
        var scoredTime=new PoolTestClock();var scored=new ExpiringProxyPool(2,60,scoredTime);scored.Merge(batch.Take(2).ToArray(),scored.Timestamp);using var scoredBad=await scored.AcquireAsync();True(!scored.ReportPreparationFailure(scoredBad)&&!scored.ReportPreparationFailure(scoredBad),"first two preparation failures only add health score");scored.ReportPreparationSuccess(scoredBad);True(!scored.ReportPreparationFailure(scoredBad),"another worker success resets the shared failure score");True(!scored.ReportPreparationFailure(scoredBad)&&scored.ReportPreparationFailure(scoredBad),"three consecutive preparation failures retire the entry");True(scoredBad.Valid&&scored.Snapshot().Available==1,"retired entry stops new assignments without interrupting its active worker");
        var limited=new ExpiringProxyPool(20,60,time);limited.Merge(batch.Take(20).ToArray(),limited.Timestamp);var shared=new List<ExpiringProxyPool.Lease>();for(var i=0;i<2000;i++)shared.Add(await limited.AcquireAsync());True(shared.GroupBy(x=>x.Value.CatalogId).All(x=>x.Count()==100),"20 entries must share2000 workers evenly");var poor=shared[0];limited.Defer(poor);var cooled=limited.Snapshot();Equal(20,cooled.Available,"quality failure must retain the IP");Equal(1,cooled.Cooling,"one low-quality IP enters temporary cooling");True(!limited.NeedsRefill,"cooling is not a reason to buy another IP batch");using(var alternate=await limited.AcquireAsync())True(alternate.Value.Address!=poor.Value.Address,"retry must select another ready IP");foreach(var lease in shared)lease.Dispose();time.Advance(TimeSpan.FromSeconds(3));using(var restored=await limited.AcquireAsync())True(limited.Snapshot().Cooling==0,"cooled IP automatically returns before TTL expiry");
        var fillTime=new PoolTestClock();var desired=new ExpiringProxyPool(200,60,fillTime);desired.Merge(batch.Take(20).ToArray(),desired.Timestamp);Equal(20,desired.Snapshot().Available,"partial num200 response starts as20");Equal(180,desired.RefillDemand,"partial first response asks only for the exact deficit");desired.Merge(batch.Take(200).ToArray(),desired.Timestamp);Equal(200,desired.Snapshot().Available,"next response grows the live pool to200");Equal(200,desired.Snapshot().Usable,"all filled entries are usable");True(!desired.NeedsRefill,"full200 pool stops deficit extraction");var thresholdLeases=new List<ExpiringProxyPool.Lease>();for(var i=0;i<100;i++){var lease=await desired.AcquireAsync();desired.Evict(lease);lease.Dispose();thresholdLeases.Add(lease);}Equal(100,desired.Snapshot().Usable,"deleting100 bad entries leaves100 usable");True(!desired.NeedsRefill,"exactly100 does not refill because threshold is strictly below100");var thresholdLease=await desired.AcquireAsync();desired.Evict(thresholdLease);thresholdLease.Dispose();thresholdLeases.Add(thresholdLease);Equal(99,desired.Snapshot().Usable,"deleting101 bad entries leaves99 usable");Equal(101,desired.RefillDemand,"usable99 requests exactly101 replacements back to200");desired.Merge(batch.Skip(200).Take(desired.RefillDemand).ToArray(),desired.Timestamp);Equal(200,desired.Snapshot().Usable,"fresh entries restore200 usable");True(!desired.NeedsRefill,"restored usable pool stops extraction");Equal(101,desired.Snapshot().Evicted,"each confirmed bad entry is deleted once");var emptyTime=new PoolTestClock();var empty=new ExpiringProxyPool(2,60,emptyTime);empty.Merge(batch.Take(2).ToArray(),empty.Timestamp);var deadA=await empty.AcquireAsync();var deadB=await empty.AcquireAsync();empty.Evict(deadA);empty.Evict(deadB);deadA.Dispose();deadB.Dispose();Equal(0,empty.Snapshot().Usable,"all bad entries deleted leaves0 usable");var waiting=empty.AcquireAsync().AsTask();await Task.Delay(20);True(!waiting.IsCompleted,"worker waits instead of direct/failure when pool is0");empty.Merge(batch.Skip(2).Take(2).ToArray(),empty.Timestamp);using(var resumed=await waiting.WaitAsync(TimeSpan.FromSeconds(1)))True(resumed.Valid,"waiting worker resumes after refill");
        var multiTime=new PoolTestClock();var multi=new ExpiringProxyPool(2000,60,multiTime,refillFloor:2000);var multiBatch=Enumerable.Range(1,2000).Select(i=>new LiveProxyEntry($"198.51.{i/250}.{i%250+1}:{10000+i}",10000+i)).ToArray();multi.Merge(multiBatch,multi.Timestamp);for(var i=0;i<1000;i++){using var removed=await multi.AcquireAsync();multi.Evict(removed);}Equal(1000,multi.Snapshot().Usable,"multi-IP deleting1000 entries leaves1000");Equal(1000,multi.RefillDemand,"multi-IP requests exactly the1000-entry deficit immediately");
        var retiringTime=new PoolTestClock();var retiring=new ExpiringProxyPool(1,60,retiringTime);retiring.Merge(batch.Take(1).ToArray(),retiring.Timestamp);using var inFlight=await retiring.AcquireAsync();retiringTime.Advance(TimeSpan.FromSeconds(50));retiring.Merge(batch.Skip(1).Take(1).ToArray(),retiring.Timestamp);True(inFlight.Valid,"prefetch retirement does not invalidate already assigned unexpired work");retiringTime.Advance(TimeSpan.FromSeconds(10));True(!inFlight.Valid,"original TTL still enforced");
        var finalTime=new PoolTestClock();var finalPool=new ExpiringProxyPool(2,60,finalTime);finalPool.Merge(batch.Take(2).ToArray(),finalPool.Timestamp);Equal(2,finalPool.ResetForFreshBatch(),"end queue rotates the complete ordinary generation");Equal(0,finalPool.Snapshot().Available,"end queue waits when no clean entries exist");Equal(0,finalPool.Snapshot().Evicted,"intentional clean rotation is not a quality eviction");finalPool.Merge(batch.Take(2).ToArray(),finalPool.Timestamp);Equal(0,finalPool.Snapshot().Available,"ordinary-generation IPs stay quarantined from end retries");finalPool.Merge(batch.Skip(2).Take(2).ToArray(),finalPool.Timestamp);using(var clean=await finalPool.AcquireAsync())True(clean.Value.CatalogId>=3,"end queue only acquires a clean generation");
        Console.WriteLine("  TTL_FIXTURE seconds=60 expired=1000 leases=2000 usage=2 each; fake monotonic time, no network");
    }),
    ("Task SQLite and opt-in indexed debug trace retain retry causes", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-history-debug-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var input=Path.Combine(dir,"synthetic.txt");await File.WriteAllTextAsync(input,"sim1----MockOnly\nsim2----MockOnly\nsim3----MockOnly\nsim4----MockOnly");var store=Path.Combine(dir,"store");using var lab=new DataFileWorkspace(store);
        True(!File.Exists(Path.Combine(store,"history.sqlite")),"no history database is created in v30");var ready=lab.StartLocal("self",input,true);
        var simple=await WaitFile(lab,"self",lab.StartSimulation("self",ready.Id,new(){Concurrency=2,DelayMs=1,ValidateRowFormat=false}).Id);Equal(0L,simple.DebugAttemptsWritten,"normal mode no attempt log");Equal(0L,lab.DebugTrace("self",simple.Id).Total,"no hidden debug records");True(!Directory.EnumerateFiles(store,"attempts.jsonl",SearchOption.AllDirectories).Any(),"no debug file in normal mode");
        await using var socks=new MiniSocksServer();var closed=new TcpListener(IPAddress.Loopback,0);closed.Start();var port=((IPEndPoint)closed.LocalEndpoint).Port;closed.Stop();
        // Only the bad entry exists initially. A later refill supplies the good one;
        // entry ordering/concurrent worker timing can no longer bypass the failure under test.
        var debug=await WaitFile(lab,"self",lab.StartSimulation("self",ready.Id,new(){KeepPreparingDevices=false,Concurrency=1,UseProxyFlow=true,DebugMode=true,ProxyRetryCount=1,DelayMs=30,SuccessPercent=100,ValidateRowFormat=false},[new(){Address=$"127.0.0.1:{port}"}],(_,_)=>Task.FromResult<IReadOnlyList<ProxyPoolNode>>([new(){Address=socks.Address}])).Id);
        Equal("Completed",debug.State,"debug task done");Equal(4L,debug.Counts["PasswordCorrect"],"setup retry changed to good entry");Equal(1,debug.ProxyPoolEvicted,"confirmed bad SOCKS entry must be deleted once");True(debug.ProxyEntryFailures>0&&debug.BusinessTimeouts==0&&debug.ProxyPoolCooling==0,"SOCKS setup failure is deleted, not cooled or counted as business timeout");var trace=lab.DebugTrace("self",debug.Id,0,100);True(trace.Items.Any(x=>x.LineNumber==0&&x.WillRetry&&x.Stage is "TCPConnect" or "SOCKS5Handshake"),"failed setup proxy and retry decision retained");True(trace.Items.Any(x=>x.Stage=="MockResult"),"mock final stage retained");Equal(debug.DebugAttemptsWritten,trace.Total,"published log prefix");Equal(2,lab.DebugTrace("self",debug.Id,2,2).Items.Count,"indexed late log page");True(lab.Page("self",debug.Id,"all",1,100).Rows.All(x=>x.ProxyAddress==socks.Address),"all account rows keep the successfully bound worker proxy");
        var summary=Node.Engine.TaskDatabaseInspector.List(store).Single(item=>item.Id==debug.Id);True(summary.DatabaseRows==4,"results.sqlite keeps every committed row");using var reopened=new DataFileWorkspace(store);True(reopened.Current("self") is null,"restart shows no previous task");True(Node.Engine.TaskDatabaseInspector.List(store).Any(item=>item.DatabaseRows==4),"command line still lists the database");True(reopened.Current("self") is null,"restart keeps no task in memory");True(trace.Total>0,"debug trace was written for the current task");
        Console.WriteLine($"  SQLITE_DEBUG_FIXTURE db=SQLite3 rows=4 debugOff=0 debugOn={trace.Total} evicted=1 deletedBadEntry=true changedEntry=true");
    }),
    ("num200 deficit refill is single-flight while the first small response already works", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-refill-stop-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"synthetic.txt");await File.WriteAllTextAsync(path,string.Join('\n',Enumerable.Repeat("sim----MockOnly",20)));using var lab=new DataFileWorkspace(Path.Combine(dir,"store"));var ready=lab.StartLocal("self",path,true);await using var socks=new MiniSocksServer();var calls=0;var running=0;var peak=0;var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IReadOnlyList<ProxyPoolNode>> Refill(int requested,CancellationToken token){Equal(199,requested,"first partial1 requests the exact199-entry deficit");Interlocked.Increment(ref calls);var active=Interlocked.Increment(ref running);peak=Math.Max(peak,active);entered.TrySetResult();try{await Task.Delay(10000,token);return [new(){Address=socks.Address}];}finally{Interlocked.Decrement(ref running);}}
        var timer=Stopwatch.StartNew();var view=lab.StartSimulation("self",ready.Id,new(){Concurrency=2,UseProxyFlow=true,ProxyTtlSeconds=60,DelayMs=400,ValidateRowFormat=false},[new(){Address=socks.Address}],Refill);Equal(200,view.ProxyPoolTarget,"provider request target");Equal(1,view.ProxyPoolAvailable,"first partial response starts immediately");await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));True(timer.ElapsedMilliseconds>=950,"deficit supplement no earlier than1s");await Task.Delay(1100);Equal(1,calls,"no second request while first awaits");lab.Cancel("self",view.Id);var final=await WaitFile(lab,"self",view.Id);Equal("Cancelled",final.State,"stop finishes");Equal(0,running,"no orphan refill");Equal(1,peak,"single-flight provider");
    }),
    ("Expired first batch is replaced while in-flight mock jobs finish", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-refill-ttl-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"synthetic.txt");await File.WriteAllTextAsync(path,string.Join('\n',Enumerable.Repeat("sim----MockOnly",12)));using var lab=new DataFileWorkspace(Path.Combine(dir,"store"));var ready=lab.StartLocal("self",path,true);await using var socks=new MiniSocksServer();var calls=0;
        async Task<IReadOnlyList<ProxyPoolNode>> Refill(int _,CancellationToken token){Interlocked.Increment(ref calls);await Task.Delay(30,token);return [new(){Address=socks.Address}];}
        var final=await WaitFile(lab,"self",lab.StartSimulation("self",ready.Id,new(){Concurrency=2,UseProxyFlow=true,ProxyTtlSeconds=1,DelayMs=250,SuccessPercent=100,ValidateRowFormat=false},[new(){Address=socks.Address}],Refill).Id);Equal("Completed",final.State,"no stale-assignment hang");Equal(12L,final.Counts["PasswordCorrect"],"all simulated rows finish");True(calls>=1&&final.ProxyPoolRefills>=2&&final.ProxyPoolExpired>=1,"actual expiry and replacement");Equal(0L,final.Counts["Timeout"],"in-flight leases not forcibly aborted onTTL");
    }),
    ("First200 proxy entries share all2000 slots without another extraction", () => RunSync(() =>
    {
        var plan=new ProxySlotPlan(2000,200);var slots=new int[200];for(var slot=0;slot<2000;slot++)slots[plan.NodeIndex(slot)]++;
        True(slots.All(n=>n==10),"exactly10 simultaneous slots per entry");Equal(200,plan.ActiveNodes,"no waiting for2000 entries");Equal(10,plan.Minimum,"floor reuse");Equal(10,plan.Maximum,"ceil reuse");
        var uneven=new ProxySlotPlan(2001,200);var groups=Enumerable.Range(0,2001).GroupBy(uneven.NodeIndex).Select(g=>g.Count()).ToArray();Equal(10,groups.Min(),"uneven floor");Equal(11,groups.Max(),"uneven ceil");
        var partial=new ProxySlotPlan(2000,20);Equal(20,partial.ActiveNodes,"partial first response starts immediately");Equal(100,partial.Maximum,"20 entries evenly share2000 workers");Throws<ArgumentOutOfRangeException>(()=>new ProxySlotPlan(2000,0));
        Console.WriteLine("  FIRST_BATCH_PLAN target=200 entries=200 asyncSlots=2000 perEntry=10 partial20PerEntry=100; NO NETWORK");
    })),
    ("Fresh pool uses one unchanged num200 API response, dedups and never retains stale failures", async () =>
    {
        const string url="http://usapi.udealproxy.com:7777/iplist?fixture=synthetic&num=200&region=any";var fail=false;
        var text=string.Join('\n',Enumerable.Range(1,200).Select(i=>$"192.0.2.{i%250+1}:{i}"));
        using var handler=new StubHandler((request,_)=>{Equal(url,request.RequestUri!.OriginalString,"original num/query preserved");return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(fail?"白名单不存在103.151.173.96":text+"\n192.0.2.2:1")});});
        using var pool=new ProxyPoolService(handler);await pool.ImportAsync(new(){Text="192.0.2.250:65500"});
        var first=await pool.ImportAsync(new(){SourceUrl=url,ReplaceExisting=true,WorkConcurrency=2000});Equal(1,handler.Calls,"no extra extraction to match slot count");Equal(200,first.LatestNodes.Count,"fresh entries");Equal(200,first.Total,"old entries discarded");Equal(1,first.Duplicates,"batch duplicate removed");Equal(2000,pool.Snapshot().WorkConcurrency,"work slots independent of pool size");Equal(1,pool.Snapshot().BatchRequests,"one batch");
        fail=true;var second=await pool.ImportAsync(new(){SourceUrl=url,ReplaceExisting=true,WorkConcurrency=2000});Equal("WhitelistRequired",second.Outcome,"white list branch");Equal(0,pool.Snapshot().Nodes.Count,"failed fresh batch cannot reuse old entries");Equal(2,handler.Calls,"only second explicit attempt made second request");
    }),
    ("Real SOCKS5 shared slots and persisted row entry mapping agree", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-shared-pool-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"synthetic.txt");await File.WriteAllTextAsync(path,string.Join('\n',Enumerable.Range(1,16).Select(i=>$"sim{i}----MockOnly")));
        var store=Path.Combine(dir,"store");using var lab=new DataFileWorkspace(store);var ready=lab.StartLocal("self",path,true);using var stop=new CancellationTokenSource();var arrived=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var counts=new int[4];var total=0;var extra=0;
        var listeners=new List<TcpListener>();var acceptors=new List<Task>();var handlers=new ConcurrentBag<Task>();var nodes=new List<ProxyPoolNode>();
        for(var i=0;i<4;i++)
        {
            var node=i;var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();listeners.Add(listener);nodes.Add(new(){Address=$"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"});
            acceptors.Add(Task.Run(async()=>{try{while(!stop.IsCancellationRequested){var client=await listener.AcceptTcpClientAsync(stop.Token);handlers.Add(Task.Run(async()=>{using(client){var stream=client.GetStream();var hello=new byte[3];await stream.ReadExactlyAsync(hello,stop.Token);if(!hello.SequenceEqual(new byte[]{5,1,0}))Interlocked.Increment(ref extra);Interlocked.Increment(ref counts[node]);if(Interlocked.Increment(ref total)==16)arrived.TrySetResult();await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10),stop.Token);await stream.WriteAsync(new byte[]{5,0},stop.Token);var b=new byte[1];if(await stream.ReadAsync(b,stop.Token)>0)Interlocked.Increment(ref extra);}}));}}catch(OperationCanceledException){}}));
        }
        try
        {
            var final=await WaitFile(lab,"self",lab.StartSimulation("self",ready.Id,new(){Concurrency=16,UseProxyFlow=true,DelayMs=150,ValidateRowFormat=false},nodes).Id);
            Equal("Completed",final.State,"all jobs done");Equal(16L,final.ProxyHandshakeSucceeded,"16 real greetings");True(counts.All(n=>n==4),"4 simultaneous jobs per first-batch entry");Equal(16,final.PeakInFlight,"slots not capped to4 entries");Equal(4,final.ProxySlotsPerNodeMin,"published floor");Equal(4,final.ProxySlotsPerNodeMax,"published ceil");Equal(0,extra,"greeting only, no CONNECT");
            var page=lab.Page("self",final.Id,"all",1,100);foreach(var node in nodes)Equal(4,page.Rows.Count(x=>x.ProxyAddress==node.Address),"disk rows retain actual worker entry");
            True(lab.Page("self",final.Id,"all",1,100).Rows.Select(x=>x.ProxyAddress).SequenceEqual(page.Rows.Select(x=>x.ProxyAddress)),"proxy mapping is stable across reads");using var reopened=new DataFileWorkspace(store);True(reopened.Current("self") is null,"restart shows no task");
            Console.WriteLine("  SHARED_SOCKS_FIXTURE entries=4 slots=16 observedPerEntry=4 recordBytes=32 CONNECT=0");
        }
        finally{stop.Cancel();foreach(var listener in listeners)listener.Stop();await Task.WhenAll(acceptors);try{await Task.WhenAll(handlers);}catch(OperationCanceledException){}}
    }),
    ("Local mock 2000 async slots preserve physical order and deterministic categories", async () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "node-mock-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "synthetic.txt"); var bytes = Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Range(1, 6000).Select(i => $"sim{i:D10}----MockOnly{i:D10}")));
        await File.WriteAllBytesAsync(path, bytes); using var lab = new DataFileWorkspace(Path.Combine(directory, "store"));
        var parsed = await WaitFile(lab, "self", lab.StartLocal("self", path).Id);
        var mock = await WaitFile(lab, "self", lab.StartSimulation("self", parsed.Id, new() { Concurrency = 2000, DelayMs = 30 }).Id);
        Equal("Completed", mock.State, "mock completion"); Equal(6000L, mock.RowsCommitted, "no lost or duplicated physical rows");
        Equal(2000, mock.PeakInFlight, "real delayed mock operations reached 2000, not OS threads");
        True(mock.ReorderPeak <= mock.QueueCapacity, "bounded reorder window"); Equal(0, mock.InFlight, "all mock operations drained");
        var expected = Enumerable.Range(1, 6000).LongCount(i => DataFileWorkspace.MockCorrect(i, 20261201, 20));
        Equal(expected, mock.Counts["PasswordCorrect"], "seeded correct count"); Equal(Enumerable.Range(1,6000).LongCount(i=>DataFileWorkspace.MockOutcome(i,20261201,20)=="PasswordIncorrect"), mock.Counts["PasswordIncorrect"], "incorrect count");
        Equal(6000L,mock.Counts.Values.Sum(),"eight classes cover every physical row");
        Equal(parsed.Sha256, mock.Sha256, "original bytes identical");
        var page = lab.Page("self", mock.Id, "all", 60, 100); Equal(5901L, page.Rows[0].LineNumber, "late page in physical order");
        using var all = new MemoryStream(); await lab.ExportAsync("self", mock.Id, "all", all, CancellationToken.None); True(all.ToArray().SequenceEqual(bytes), "mock all export exact bytes");
        using var correct = new MemoryStream(); await lab.ExportAsync("self", mock.Id, "PasswordCorrect", correct, CancellationToken.None);
        var lines = Encoding.UTF8.GetString(bytes).Split('\n'); var wanted = string.Concat(lines.Select((line,i) => (line,i)).Where(p => DataFileWorkspace.MockCorrect(p.i + 1,20261201,20)).Select(p => p.line + (p.i == lines.Length-1 ? "" : "\n")));
        Equal(wanted, Encoding.UTF8.GetString(correct.ToArray()), "category export preserves original row bytes and delimiters");
        True(mock.CpuTotalMs >= 0 && mock.ProcessorCount > 0 && mock.ProcessThreads > 0, "observed process telemetry");
        Console.WriteLine($"  MOCK configured=2000 peak={mock.PeakInFlight} rows={mock.RowsCommitted} correct={expected} cpuAverage={mock.CpuAveragePercent:F2}% threads={mock.ProcessThreads}; NO NETWORK");
    }),
    ("Mock format, seed, cancellation and retained prefix", async () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "node-mock-edge-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "input.txt"); await File.WriteAllTextAsync(path, "a----b\r\nno-separator\n----missing\r\nmissing----\n\nlast----value");
        using var lab = new DataFileWorkspace(Path.Combine(directory, "store")); var parsed = await WaitFile(lab, "self", lab.StartLocal("self", path).Id);
        Throws<ArgumentException>(() => lab.StartSimulation("self", parsed.Id, new() { Concurrency=0 }));
        var result = await WaitFile(lab, "self", lab.StartSimulation("self", parsed.Id, new() { Concurrency=2, DelayMs=1, SuccessPercent=100 }).Id);
        Equal(2L,result.Counts["PasswordCorrect"],"format-correct rows");Equal(3L,result.Counts["Other"],"only malformed non-empty rows enter Other");Equal(1L,result.Counts["Skipped"],"empty row is auto-skipped");
        var slow = lab.StartSimulation("self", parsed.Id, new() { Concurrency=1, DelayMs=1000 }); await Task.Delay(30); lab.Cancel("self",slow.Id);
        var cancelled = await WaitFile(lab,"self",slow.Id); Equal("Cancelled",cancelled.State,"mock cancellation terminal");
        Equal(cancelled.RowsCommitted,cancelled.Counts.Values.Sum(),"prefix counts consistent");
        True(!lab.IsBusy,"scan gate released after cancellation");
    }),
    ("Validation start is not inferred from scanner Running or scan rates", () => RunSync(() =>
    {
        var scan=new DataFileView{Mode="ParseOnly_NoBusinessValidation",State="Running",Concurrency=2000,CurrentRowsPerSecond=99999};
        True(!scan.ValidationStarted,"running scan does not start validation");True(!(scan with{State="Completed"}).ValidationStarted,"completed scan still unvalidated");
        True((scan with{Mode="LocalMock_AccountPassword_NoNetwork"}).ValidationStarted,"local mock explicitly started");
        True((scan with{Mode="ProxyGreetingMock_NoConnectTarget_NoGoogle"}).ValidationStarted,"proxy mock explicitly started");
        True(!(scan with{Mode="Unknown"}).ValidationStarted,"unknown mode never pretends validation");
        var defaults=new FileSimulationRequest();Equal(3000,defaults.MinDelayMs,"internal minimum");Equal(5000,defaults.MaxDelayMs,"internal maximum");
    })),
    ("Completion speed uses full one-second intervals, holds and decays to zero", () => RunSync(() =>
    {
        var rate=new CompletionRateWindow();True(!rate.TrySample(500,200),"no half-second sample");Equal(0d,rate.Current,"warmup zero");
        True(rate.TrySample(1000,300),"full second");Equal(300d,rate.Current,"300 completions per second");True(!rate.TrySample(1500,350),"hold across disk commits");Equal(300d,rate.Current,"unchanged half-second");
        True(rate.TrySample(2000,400),"second window");Equal(100d,rate.Current,"delta, not lifetime average");True(!rate.TrySample(2001,500),"no1ms spike");Equal(100d,rate.Current,"hold1ms");
        True(rate.TrySample(3000,500),"third second");True(rate.TrySample(4000,500),"idle second sampled");Equal(0d,rate.Current,"no results -> zero");Throws<ArgumentOutOfRangeException>(()=>rate.TrySample(4500,499));
    })),
    ("Recognized header encoding and delimiter accompany ready file", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-recognize-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"input.txt");using var lab=new DataFileWorkspace(Path.Combine(dir,"store"));
        await File.WriteAllBytesAsync(path,new byte[]{239,187,191}.Concat(Encoding.UTF8.GetBytes("sim----MockOnly\n")).ToArray());var bom=lab.StartLocal("bom",path,true);Equal("UTF-8 BOM",bom.HeaderEncoding,"BOM tag");Equal("账号----密码",bom.DetectedRecordFormat,"four hyphens");Equal(0L,bom.RowsCommitted,"recognition is not validation");
        await File.WriteAllTextAsync(path,"sim---MockOnly\n");var plain=lab.StartLocal("plain",path,true);Equal("UTF-8",plain.HeaderEncoding,"plain tag");Equal("账号---密码",plain.DetectedRecordFormat,"three-compatible tag");True(plain.PreflightBytes<=65536&&plain.PreflightRows==1,"bounded header only");
    }),
    ("Live simulator publishes one-second samples independently of disk commit", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-speed-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"input.txt");await File.WriteAllTextAsync(path,string.Join('\n',Enumerable.Repeat("sim----MockOnly",2500)));using var lab=new DataFileWorkspace(Path.Combine(dir,"store"));var ready=lab.StartLocal("self",path,true);
        var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=20,DelayMs=30,ValidateRowFormat=false});DataFileView? previous=null;var windows=new HashSet<long>();var deadline=DateTime.UtcNow.AddSeconds(30);
        while(job.State=="Running")
        {
            True(DateTime.UtcNow<deadline,"finite speed fixture");job=lab.Get("self",job.Id);Equal(1,job.SpeedAverageSeconds,"one-second contract");
            if(job.State=="Running")
            {
                if(previous is not null&&previous.CurrentSpeedSampleMs==job.CurrentSpeedSampleMs)Equal(previous.CurrentRowsPerSecond,job.CurrentRowsPerSecond,"hold until next sample");
                if(job.CurrentSpeedSampleMs>0){True(job.CurrentSpeedWindowMs>=1000,"never subsecond");True(Math.Abs(job.CurrentRowsPerSecond-job.CurrentSpeedSampleRows*1000d/job.CurrentSpeedWindowMs)<1e-6,"literal sampled mean");windows.Add(job.CurrentSpeedSampleMs);}
            }
            previous=job;await Task.Delay(15);
        }
        Equal("Completed",job.State,"speed run done");Equal(0d,job.CurrentRowsPerSecond,"terminal zero, no short final spike");True(windows.Count>=2,"multiple observed windows");
    }),
    ("Read total and classified completion are separate bounded live counters", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-progress-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"input.txt");await File.WriteAllTextAsync(path,string.Join('\n',Enumerable.Repeat("sim----MockOnly",600)));
        using var lab=new DataFileWorkspace(Path.Combine(dir,"store"));var ready=lab.StartLocal("self",path,true);Equal(0L,ready.RowsRead??-1,"selection does not preload rows");Equal(0L,ready.TotalRows,"total is unknown before start");Equal(0L,ready.RowsCommitted,"registration is not validation completion");
        var job=lab.StartSimulation("self",ready.Id,new(){Concurrency=20,DelayMs=80,ValidateRowFormat=false});var fullyLoadedBeforeCompletion=false;var previousRead=0L;var deadline=DateTime.UtcNow.AddSeconds(15);
        while(job.State=="Running")
        {
            True(DateTime.UtcNow<deadline,"finite counter fixture");job=lab.Get("self",job.Id);var read=job.RowsRead??-1;True(read>=previousRead,"published read never regresses");previousRead=read;True(read>=job.RowsCommitted&&read<=600,"read includes completed prefix");True(read-job.RowsCommitted<=job.QueueCapacity,"loaded shard stays inside its adaptive bound");if(read==600&&job.RowsCommitted<600)fullyLoadedBeforeCompletion=true;await Task.Delay(15);
        }
        Equal("Completed",job.State,"counter completion");True(job.QueueCapacity>=100640,"20 workers keep the 100k base plus memory-adaptive headroom");Equal(600L,job.RowsRead??-1,"exact admitted final total");Equal(600L,job.TotalRows,"small file exact total is known before finish");Equal(600L,job.RowsCommitted,"only classified results complete");True(fullyLoadedBeforeCompletion,"small file is loaded in one batch before validation finishes");
    }),
    ("Account password parser prefers four hyphens and preserves password bytes", () => RunSync(() =>
    {
        foreach(var (line,account,password) in new[]{("sim----MockOnly","sim","MockOnly"),("sim---MockOnly","sim","MockOnly"),("sim----Mock----tail","sim","Mock----tail"),("sim-----","sim","-"),("用户----密码","用户","密码")})
        {
            var b=Encoding.UTF8.GetBytes(line);True(AccountPasswordFormat.TrySplit(b,out var at,out var delimiter),"parse valid format");Equal(account,Encoding.UTF8.GetString(b.AsSpan(0,at)),"parsed account");Equal(password,Encoding.UTF8.GetString(b.AsSpan(at+delimiter)),"parsed password unchanged");
        }
        foreach(var line in new[]{"", "no separator", "----value", "value----", "value---", "   ----value", "value----   "})True(!AccountPasswordFormat.TrySplit(Encoding.UTF8.GetBytes(line),out _,out _),"reject missing/blank field");
    })),
    ("Streaming format checker matches readiness checker beyond sample", async () =>
    {
        var dir=Path.Combine(Path.GetTempPath(),"node-format-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"input.txt");
        await File.WriteAllTextAsync(path,string.Join('\n',Enumerable.Repeat("sim----MockOnly",100).Concat(new[]{"   ----MockOnly","sim----   ","sim-----"})));using var lab=new DataFileWorkspace(Path.Combine(dir,"store"));
        var ready=lab.StartLocal("self",path,true);Equal(1,ready.PreflightRows,"bounded header check only");var final=await WaitFile(lab,"self",lab.StartSimulation("self",ready.Id,new(){Concurrency=32,DelayMs=1}).Id);
        var rows=lab.Page("self",final.Id,"all",2,100).Rows;Equal(3,rows.Count,"tail rows");True(rows.Take(2).All(x=>x.Status=="Other"&&x.Detail.Contains("格式错误")),"malformed tail never simulated as valid");True(!rows[2].Detail.Contains("格式错误"),"hyphen password parse preserved");
        await File.WriteAllTextAsync(path,"sim----MockOnly\n   ----value");Equal("Ready",lab.StartLocal("other",path,true).State,"does not prevalidate every row");
    }),
    ("File registration does not preload; validation starts the bounded100k reader", async () =>
    {
        var directory=Path.Combine(Path.GetTempPath(),"node-preflight-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        var path=Path.Combine(directory,"input.txt");var line="sim----"+new string('x',1016)+"\n";var bytes=Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(line,4096)));await File.WriteAllBytesAsync(path,bytes);
        var store=Path.Combine(directory,"store");string id;
        using(var lab=new DataFileWorkspace(store))
        {
            var ready=lab.StartLocal("self",path,prepareOnly:true);id=ready.Id;Equal("Ready",ready.State,"file is registered without loading rows");Equal("PreflightOnly_NoBusinessValidation",ready.Mode,"registration mode");
            Equal(0L,ready.PreflightBytes,"no data shard is preloaded");Equal(1,ready.PreflightRows,"only first readable account is format checked");Equal(0L,ready.RowsRead??0,"row reader has not started");Equal(0L,ready.TotalRows,"total remains unknown before start");Equal(0L,ready.RowsCommitted,"registration is not validation");Equal("",ready.Sha256,"registration does not claim result checksum");True(!ready.ValidationStarted&&!lab.IsBusy,"idle until explicit Start");await Task.Delay(100);var unchanged=lab.Get("self",id);Equal(0L,unchanged.RowsRead??0,"no background reader after selection");Equal(0L,unchanged.TotalRows,"no background count after selection");Equal(0L,lab.Page("self",id,"all",1,100).Total,"no fabricated result rows");
        // v30: the same process keeps the registered task; nothing reopens from disk.
        {
            var reopened=lab.Get("self",id);Equal("Ready",reopened.State,"registered manifest reopens");Equal(0L,reopened.RowsRead??0,"reopen does not start preload");var started=lab.StartSimulation("self",id,new(){Concurrency=2000,DelayMs=1});True(started.ValidationStarted,"click starts the reader");
            var final=await WaitFile(lab,"self",started.Id);Equal("Completed",final.State,"stream completion");Equal(4096L,final.TotalRows,"exact count at EOF");Equal(4096L,final.Counts.Values.Sum(),"all rows categorized");
            using var output=new MemoryStream();await lab.ExportAsync("self",final.Id,"all",output,CancellationToken.None);True(output.ToArray().SequenceEqual(bytes),"streamed results preserve full source bytes");
        }
        }
        var largePath=Path.Combine(directory,"large.txt");const int largeRows=300_005;await File.WriteAllTextAsync(largePath,string.Concat(Enumerable.Repeat("sim----MockOnly\n",largeRows)));
        using(var lab=new DataFileWorkspace(Path.Combine(directory,"large-store")))
        {
            var ready=lab.StartLocal("large",largePath,true);Equal(0L,ready.RowsRead??0,"large file is not preloaded");Equal(0L,ready.TotalRows,"large total remains unknown");await Task.Delay(100);Equal(0L,lab.Get("large",ready.Id).RowsRead??0,"large file has no background reader");
            var running=lab.StartSimulation("large",ready.Id,new(){Concurrency=2000,DelayMs=1,ValidateRowFormat=false,ProxyRetryCount=3});
            True(running.ValidationStarted,"validation owns the first read");True(running.QueueCapacity>=260_000,"2000 workers and three retries keep at least a bounded 260k read-ahead window");
            var sqlBulkClock=Stopwatch.StartNew();var completed=await WaitFile(lab,"large",running.Id,60);Console.WriteLine($"SQLITE_BULK rows={largeRows} elapsedMs={sqlBulkClock.ElapsedMilliseconds} budgetSeconds=60 sourceBytes={new FileInfo(largePath).Length}");Equal("Completed",completed.State,"large validation completion");Equal((long)largeRows,completed.RowsCommitted,"validation continues beyond first100k shard");Equal((long)largeRows,completed.TotalRows,"validation publishes exact EOF total");
            var tail=lab.Page("large",completed.Id,"all",(largeRows-1)/100+1,100).Rows;Equal(5,tail.Count,"rows beyond100k are indexed");Equal((long)largeRows,tail[^1].LineNumber,"last physical row retained");
        }
        True((await File.ReadAllBytesAsync(path)).SequenceEqual(bytes),"original never changed");
    }),
    ("High-memory read-ahead can cover a typical2GiB file while retaining retry floor and hard bound", () => RunSync(() =>
    {
        var method=typeof(DataFileWorkspace).GetMethod("ReadAheadCapacity",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)??throw new Exception("read-ahead planner missing");
        int Plan(long bytes,int concurrency=2000,int retries=3)=>(int)(method.Invoke(null,new object?[]{new FileSimulationRequest{Concurrency=concurrency,ProxyRetryCount=retries},bytes})??-1);
        Equal(260_000,Plan(64L*1024*1024),"low memory retains the retry-safe floor");
        Equal(33_554_432,Plan(16L*1024*1024*1024),"16GiB uses half its container-aware memory for a large sliding window");
        Equal(100_000_000,Plan(64L*1024*1024*1024),"64GiB reaches the100m cap and can pre-read a typical2GiB/50m-row file through EOF");
        Equal(100_000_000,Plan(2L*1024*1024*1024*1024),"very large hosts retain the100m hard safety bound");
    })),
    ("Upload completes to bounded Ready; bad sample rejected without a task", async () =>
    {
        var directory=Path.Combine(Path.GetTempPath(),"node-preflight-upload-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);using var lab=new DataFileWorkspace(directory);
        var bytes=Encoding.UTF8.GetBytes("sim1---MockOnly1\r\nsim2----MockOnly2");var u=lab.CreateUpload("self",new(){Name="upload.txt",Size=bytes.Length});await lab.AppendChunkAsync("self",u.Id,0,new MemoryStream(bytes),CancellationToken.None);
        var ready=lab.FinishUpload("self",u.Id,prepareOnly:true);Equal("Ready",ready.State,"no upload scan");Equal(1,ready.PreflightRows,"first example only");Equal(0L,ready.RowsCommitted,"not validation");
        var path=Path.Combine(directory,"bad.txt");await File.WriteAllTextAsync(path,"no separator");Throws<FormatException>(()=>lab.StartLocal("bad",path,prepareOnly:true));True(lab.Current("bad") is null&&!lab.IsBusy,"rejection publishes no ready job");
        await File.WriteAllBytesAsync(path,new byte[]{255,254,0});Throws<FormatException>(()=>lab.StartLocal("bad",path,prepareOnly:true));await File.WriteAllTextAsync(path,"");Throws<FormatException>(()=>lab.StartLocal("bad",path,prepareOnly:true));
    }),
    ("Generic data file preserves bytes, categories and O(1) pages", async () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "node-file-fixture-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "data.txt"); var bytes = Encoding.UTF8.GetBytes("\uFEFF137.184.119.209:8546\r\n\r\n普通数据\nlast"); await File.WriteAllBytesAsync(path, bytes);
        using var lab = new DataFileWorkspace(Path.Combine(directory, "store")); var started = lab.StartLocal("self", path); var final = await WaitFile(lab, "self", started.Id);
        Equal("Completed", final.State, "generic parse completes"); Equal(4L, final.RowsCommitted, "physical records incl empty"); Equal(3L, final.Counts["Parsed"], "IP-looking line is ordinary data"); Equal(1L, final.Counts["Empty"], "empty category");
        var page = lab.Page("self", started.Id, "all", 2, 2); Equal(2, page.Rows.Count, "server-side second page"); Equal(3L, page.Rows[0].LineNumber, "ordinal stable");
        using var output = new MemoryStream(); await lab.ExportAsync("self", started.Id, "all", output, CancellationToken.None); True(output.ToArray().SequenceEqual(bytes), "all export exact original bytes");
        using var filtered = new MemoryStream(); await lab.ExportAsync("self", started.Id, "Empty", filtered, CancellationToken.None); True(filtered.ToArray().SequenceEqual(Encoding.UTF8.GetBytes("\r\n")), "category export only empty record");
        True(final.BufferBudgetBytes <= 6 * 1024 * 1024, "explicit bounded I/O buffers (runtime/HTTP memory measured separately)");
        Throws<ArgumentException>(() => lab.Page("self", started.Id, "all", 1, 501));
        await File.AppendAllTextAsync(path, "changed"); Throws<InvalidDataException>(() => lab.Page("self", started.Id, "all", 1, 100));
    }),
    ("Data file chunk upload resumes without duplicate appends", async () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "node-upload-fixture-" + Guid.NewGuid().ToString("N")); using var lab = new DataFileWorkspace(directory);
        var bytes = Encoding.UTF8.GetBytes("one\r\ntwo\nthree"); var upload = lab.CreateUpload("alice", new UploadFileRequest { Name = "sample.txt", Size = bytes.Length });
        using (var a = new MemoryStream(bytes[..5])) upload = await lab.AppendChunkAsync("alice", upload.Id, 0, a, CancellationToken.None);
        Equal(5L, lab.Upload("alice", upload.Id).Received, "resume offset persists");
        try { using var conflict = new MemoryStream(bytes); await lab.AppendChunkAsync("alice", upload.Id, 0, conflict, CancellationToken.None); throw new Exception("duplicate append accepted"); } catch (InvalidOperationException) { }
        using (var b = new MemoryStream(bytes[5..])) upload = await lab.AppendChunkAsync("alice", upload.Id, 5, b, CancellationToken.None);
        var job = lab.FinishUpload("alice", upload.Id); var final = await WaitFile(lab, "alice", job.Id); Equal(3L, final.RowsCommitted, "uploaded rows");
        Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(), final.Sha256, "cached source hash");
        True(lab.Current("bob") is null, "other owner cannot see file");
    }),
    ("Data scanner handles split CRLF, overlong and invalid UTF8", async () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "node-lines-fixture-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory); var path = Path.Combine(directory, "edges.txt");
        using (var f = File.Create(path)) { f.Write(Enumerable.Repeat((byte)'x', 1024 * 1024 - 1).ToArray()); f.Write(Encoding.ASCII.GetBytes("\r\n")); f.Write([255, 10]); f.Write(new byte[1024 * 1024 + 1]); f.WriteByte(10); f.Write(Encoding.ASCII.GetBytes("tail")); }
        using var lab = new DataFileWorkspace(Path.Combine(directory, "store")); var job = lab.StartLocal("self", path); var final = await WaitFile(lab, "self", job.Id);
        Equal("Completed", final.State, "edge scan"); Equal(4L, final.RowsCommitted, "split CRLF is one delimiter"); Equal(2L, final.Counts["Parsed"], "first and tail ordinary data"); Equal(1L, final.Counts["InvalidUtf8"], "bad encoding"); Equal(1L, final.Counts["TooLong"], "bounded long line");
        using var output = new MemoryStream(); await lab.ExportAsync("self", job.Id, "all", output, CancellationToken.None); Equal(new FileInfo(path).Length, output.Length, "all edge bytes preserved");
    }),
    ("Random local waits and background category export publish exact files", async () =>
    {
        var directory = Path.Combine(Path.GetTempPath(), "node-export-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var path = Path.Combine(directory,"synthetic.txt");var bytes=Encoding.UTF8.GetBytes("a---p\r\nb----q\nc---r");await File.WriteAllBytesAsync(path,bytes);
        using var lab=new DataFileWorkspace(Path.Combine(directory,"store"));var parsed=await WaitFile(lab,"self",lab.StartLocal("self",path).Id);
        var mock=await WaitFile(lab,"self",lab.StartSimulation("self",parsed.Id,new(){Concurrency=3,MinDelayMs=2,MaxDelayMs=6,SuccessPercent=100}).Id);
        Equal(3L,mock.Counts["PasswordCorrect"],"three and four separator compatibility");True(mock.ScheduledDelayMinMs>=2&&mock.ScheduledDelayMaxMs<=6,"actual scheduled random bounds");
        Throws<ArgumentException>(()=>lab.StartSimulation("self",mock.Id,new(){MinDelayMs=6000,MaxDelayMs=2000}));
        var export=lab.StartExport("self",mock.Id,"PasswordCorrect");
        for(var i=0;i<200&&export.State=="Running";i++){await Task.Delay(5);export=lab.GetExport("self",export.Id);}
        Equal("Completed",export.State,"export final publication");Equal(100d,export.Percent,"export progress completion");Equal(3L,export.RowsWritten,"all category rows across pages");
        True(File.ReadAllBytes(lab.ExportDownloadPath("self",export.Id)).SequenceEqual(bytes),"background export preserves exact bytes");
        Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(),export.Sha256,"export hash committed");
        using var reopened=new DataFileWorkspace(Path.Combine(directory,"store"));Equal("Completed",reopened.GetExport("self",export.Id).State,"export manifest survives process recreation");
    }),
    ("SOCKS5 worker binds one checked route before device and accounts, never CONNECT or Google", async () =>
    {
        var directory=Path.Combine(Path.GetTempPath(),"node-socks-mock-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        var path=Path.Combine(directory,"synthetic.txt");await File.WriteAllTextAsync(path,string.Join('\n',Enumerable.Range(1,128).Select(i=>$"sim{i}---MockOnly")));
        using var lab=new DataFileWorkspace(Path.Combine(directory,"store"));var parsed=await WaitFile(lab,"self",lab.StartLocal("self",path).Id);
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start(4096);var port=((IPEndPoint)listener.LocalEndpoint).Port;
        using var stop=new CancellationTokenSource();var handlers=new ConcurrentBag<Task>();var greetings=0;var extraBytes=0;
        var accept=Task.Run(async()=>{try{while(!stop.IsCancellationRequested){var client=await listener.AcceptTcpClientAsync(stop.Token);handlers.Add(Task.Run(async()=>{using(client){var stream=client.GetStream();var hello=new byte[3];await stream.ReadExactlyAsync(hello,stop.Token);if(!hello.SequenceEqual(new byte[]{5,1,0}))Interlocked.Increment(ref extraBytes);Interlocked.Increment(ref greetings);await stream.WriteAsync(new byte[]{5,0},stop.Token);var b=new byte[1];if(await stream.ReadAsync(b,stop.Token)>0)Interlocked.Increment(ref extraBytes);}}));}}catch(OperationCanceledException){}});
        var mock=await WaitFile(lab,"self",lab.StartSimulation("self",parsed.Id,new(){UseProxyFlow=true,Concurrency=64,DelayMs=200,SuccessPercent=100},[new(){Address=$"127.0.0.1:{port}"}]).Id);
        stop.Cancel();listener.Stop();await accept;try{await Task.WhenAll(handlers);}catch(OperationCanceledException){}
        Equal("Completed",mock.State,"SOCKS mock completion");Equal(64L,mock.ProxyHandshakeAttempts,"one real TCP greeting per effective worker");Equal(64L,mock.ProxyHandshakeSucceeded,"all worker setup greetings successful");Equal(64,greetings,"server observed one setup greeting per worker");Equal(0,extraBytes,"setup probe sends no SOCKS CONNECT/destination bytes");Equal(128L,mock.Counts["PasswordCorrect"],"all rows use worker-bound route");True(mock.PeakInFlight<=64,"SOCKS concurrency bound");
        Console.WriteLine($"  SOCKS_GREETING_FIXTURE attempts={greetings} peak={mock.PeakInFlight} CONNECT=0 Google=0");
        var failedTask=lab.StartSimulation("self",parsed.Id,new(){KeepPreparingDevices=false,UseProxyFlow=true,Concurrency=64,DelayMs=1,SuccessPercent=100},[new(){Address=$"127.0.0.1:{port}"}]);await Task.Delay(350);var failed=lab.Get("self",failedTask.Id);
        Equal("Running",failed.State,"SOCKS5 setup outage must not terminate the task");Equal(0L,failed.RowsCommitted,"failed setup consumes no account rows");lab.Cancel("self",failedTask.Id);Equal("Cancelled",(await WaitFile(lab,"self",failedTask.Id)).State,"only explicit stop ends the stalled task");
        var retriedTask=lab.StartSimulation("self",parsed.Id,new(){KeepPreparingDevices=false,UseProxyFlow=true,Concurrency=64,DelayMs=1,ProxyRetryCount=1},[new(){Address=$"127.0.0.1:{port}"}]);await Task.Delay(350);var retried=lab.Get("self",retriedTask.Id);
        Equal("Running",retried.State,"retry exhaustion must keep workers alive without direct fallback");Equal(0L,retried.RowsCommitted,"no account runs through a failed or direct route");lab.Cancel("self",retriedTask.Id);Equal("Cancelled",(await WaitFile(lab,"self",retriedTask.Id)).State,"explicit stop ends retry loop");
        Throws<ArgumentException>(()=>lab.StartSimulation("self",parsed.Id,new(){ProxyRetryCount=6}));
    }),
    ("CPU sequential known counts", () => RunSync(() =>
    {
        foreach (var pair in new[] { (2, 1L), (3, 2L), (10, 4L), (100, 25L), (1_000_000, 78_498L) })
        {
            var result = CpuWorkload.CountPrimes(new CpuRequest { Limit = pair.Item1, Degree = 1 });
            Equal(pair.Item2, result.PrimeCount, $"pi({pair.Item1})");
            Equal(1, result.Degree, "requested sequential degree");
        }
    })),
    ("Proxy dashboard projects only observed node results", () => RunSync(() =>
    {
        var sample = new RunSnapshot { Total = 8, ElapsedMs = 2000, Results = [
            new() { Index = 1, Outcome = "Success", StatusCode = 200, ExitIp = "203.0.113.1", ElapsedMs = 100 },
            new() { Index = 2, Outcome = "ExitIpFailed", StatusCode = 200, ExitIpError = "出口请求超时", ElapsedMs = 200 },
            new() { Index = 3, Outcome = "GoogleFailed" }, new() { Index = 4, Outcome = "Cancelled" },
            new() { Index = 5, Outcome = "EnvironmentLimited", StatusCode = 200 }] };
        var view = ProxyDashboard.From(sample);
        Equal(5, view.Completed, "completed workflows"); Equal(3, view.Remaining, "remaining nodes");
        Equal(2, view.GoogleOk, "exit failure does not turn Google200 into Google failure");
        Equal(2, view.GoogleFailed, "challenge is not a Google success"); Equal(1, view.Cancelled, "cancelled separate");
        Equal(1, view.ExitOk, "observed exit only"); Equal(1, view.ExitFailed, "independent exit failure");
        Equal(1, view.Timeouts, "timeout node count"); Equal(2.5, view.Rate, "average completed workflows per second");
        Equal(62.5, view.Percent, "literal completion percent");
        Equal(0d, ProxyDashboard.From(null).Rate, "empty no invented speed");
    })),
    ("Proxy dashboard filtering and all-page CSV are safe", () => RunSync(() =>
    {
        var result = new ProbeResult { Index = 1, ProxyKind = ProxyKind.Socks5, ProxyAddress = "192.0.2.1:8080", Outcome = "Success", StatusCode = 200, ExitIp = "203.0.113.1", Error = "=fixture,\"quoted\"" };
        True(ProxyDashboard.Matches(result, "usable", "203.0.113"), "exit search");
        True(!ProxyDashboard.Matches(result, "google-failed"), "filter excludes success");
        True(!ProxyDashboard.Matches(result, "all", "198.51.100"), "search excludes unrelated IP");
        var csv = ProxyDashboard.Csv(Enumerable.Range(1, 205).Select(i => result with { Index = i }));
        Equal(206, csv.Count(c => c == '\n'), "export all 205 results, not first page");
        True(csv.Contains("\"'=fixture,"), "spreadsheet formula neutralized");
        True(csv.Contains("\"\"quoted\"\""), "CSV quote escaped");
    })),
    ("CPU bounded parallel equals sequential", () => RunSync(() =>
    {
        var degree = Math.Min(4, Environment.ProcessorCount);
        var sequential = CpuWorkload.CountPrimes(new CpuRequest { Limit = 1_000_000, Degree = 1 });
        var parallel = CpuWorkload.CountPrimes(new CpuRequest { Limit = 1_000_000, Degree = degree });
        Equal(sequential.PrimeCount, parallel.PrimeCount, "parallel count");
        Equal(degree, parallel.Degree, "configured degree");
        True(parallel.ObservedWorkers >= 1, "actual worker thread observed");
        Console.WriteLine($"  CPU processorCount={parallel.ProcessorCount} degree={parallel.Degree} observedWorkerIds={parallel.ObservedWorkers} primes={parallel.PrimeCount} elapsedMs={parallel.ElapsedMs}");
    })),
    ("CPU validates bounds and cancellation", () => RunSync(() =>
    {
        Throws<ArgumentOutOfRangeException>(() => CpuWorkload.CountPrimes(new CpuRequest { Limit = 1 }));
        Throws<ArgumentOutOfRangeException>(() => CpuWorkload.CountPrimes(new CpuRequest { Limit = 10_000_001 }));
        Throws<ArgumentOutOfRangeException>(() => CpuWorkload.CountPrimes(new CpuRequest { Degree = 0 }));
        Throws<ArgumentOutOfRangeException>(() => CpuWorkload.CountPrimes(new CpuRequest { Degree = Environment.ProcessorCount + 1 }));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Throws<OperationCanceledException>(() => CpuWorkload.CountPrimes(new CpuRequest(), cancelled.Token));
    })),
    ("Scheduler rejects invalid request bounds", () => RunSync(() =>
    {
        foreach (var request in new[]
        {
            new ProbeRequest { Concurrency = 0 }, new ProbeRequest { Concurrency = -1 },
            new ProbeRequest { Count = 0 }, new ProbeRequest { Count = -1 },
            new ProbeRequest { Count = 20, Concurrency = 21 },
            new ProbeRequest { TimeoutSeconds = 0 }, new ProbeRequest { TimeoutSeconds = 121 },
            new ProbeRequest { RunId = "" }
        }) Throws<ArgumentException>(() => RunCoordinator.Validate(request));
    })),
    ("Scheduler fixture concurrency 10 / 20 total", () => SchedulerBounded(10, 20)),
    ("Scheduler fixture concurrency 20 / 20 total", () => SchedulerBounded(20, 20)),
    ("Scheduler fixture concurrency 64 / 64 total, beyond old caps", () => SchedulerBounded(64, 64)),
    ("Scheduler fixture concurrency 2000 / 2000 total", () => SchedulerBounded(2000, 2000)),
    ("Scheduler bounded queue streams 2000 items at concurrency 20", () => SchedulerBounded(20, 2000)),
    ("Scheduler validates full positive Int32 range without allocating workers", () => RunSync(() =>
        RunCoordinator.Validate(new ProbeRequest { Count = int.MaxValue, Concurrency = int.MaxValue }))),
    ("Scheduler cancel reaches one terminal per item", () => SchedulerCancel(4, 20)),
    ("Scheduler cancellation drains a large bounded queue", () => SchedulerCancel(64, 2000)),
    ("Scheduler RunId idempotence and busy rejection", SchedulerIdempotence),
    ("Proxy rejects userinfo and wrong scheme", () => RunSync(() =>
    {
        Throws<ArgumentException>(() => GoogleProbeExecutor.ValidateProxy(new ProbeRequest { ProxyKind = ProxyKind.Http, ProxyAddress = "http://alice:secret@127.0.0.1:8888" }));
        Throws<ArgumentException>(() => GoogleProbeExecutor.ValidateProxy(new ProbeRequest { ProxyKind = ProxyKind.Http, ProxyAddress = "socks5://127.0.0.1:8888" }));
        Throws<ArgumentException>(() => GoogleProbeExecutor.ValidateProxy(new ProbeRequest { ProxyKind = ProxyKind.Socks5, ProxyAddress = "http://127.0.0.1:8888" }));
        Throws<ArgumentException>(() => GoogleProbeExecutor.ValidateProxy(new ProbeRequest { ProxyKind = ProxyKind.Http, ProxyAddress = "http://127.0.0.1:8888/path" }));
        True(GoogleProbeExecutor.ValidateProxy(new ProbeRequest()) is null, "Direct explicitly has no proxy");
    })),
    ("Google fixture only HTTP 200 succeeds", GoogleStatuses),
    ("Google fixture challenge is not success", GoogleChallenge),
    ("Google fixture bounded body reads", GoogleBoundedBody),
    ("Configured Google retries are bounded and skip challenges", async () =>
    {
        var calls = 0;
        using var retry = new GoogleProbeExecutor(new ProbeRequest { RetryCount = 1 }, new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(Interlocked.Increment(ref calls) == 1 ? HttpStatusCode.BadGateway : HttpStatusCode.OK) { Content = new StringContent("fixture") })));
        var result = await retry.ExecuteAsync(1, CancellationToken.None);
        Equal("Success", result.Outcome, "transient second attempt succeeds"); Equal(2, calls, "one extra attempt only"); Equal(2, result.GoogleAttempts, "attempt count exposed");
        using var limited = new GoogleProbeExecutor(new ProbeRequest { RetryCount = 5 }, new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("limited") })));
        var stopped = await limited.ExecuteAsync(1, CancellationToken.None);
        Equal("EnvironmentLimited", stopped.Outcome, "429 stops"); Equal(1, stopped.GoogleAttempts, "429 never retried");
    }),
    ("Exit retries do not repeat successful Google checks", async () =>
    {
        var googleCalls = 0; var exitCalls = 0;
        var request = ApiBatchRequest(1) with { RetryCount = 1 };
        using var batch = new ProxyBatchExecutor(request, node => BatchFixtureExecutor(node, new StubHandler((message, _) =>
        {
            if (message.RequestUri!.Host == "www.google.com") { googleCalls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("fixture") }); }
            exitCalls++;
            return Task.FromResult(new HttpResponseMessage(exitCalls == 1 ? HttpStatusCode.BadGateway : HttpStatusCode.OK) { Content = new StringContent("{\"ip\":\"203.0.113.7\"}") });
        })));
        var result = await batch.ExecuteAsync(1, CancellationToken.None);
        Equal("Success", result.Outcome, "exit eventually succeeds"); Equal(1, googleCalls, "Google not repeated"); Equal(2, exitCalls, "exit retried once"); Equal(2, result.ExitAttempts, "exit attempts exposed");
    }),
    ("Retry exhaustion and cancellation have finite attempts", async () =>
    {
        using var executor = new GoogleProbeExecutor(new ProbeRequest { RetryCount = 2 }, new StubHandler((_, _) => throw new HttpRequestException("fixture")));
        var failed = await executor.ExecuteAsync(1, CancellationToken.None); Equal(3, failed.GoogleAttempts, "initial plus exactly two retries");
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        using var cancelledExecutor = new GoogleProbeExecutor(new ProbeRequest { RetryCount = 5 }, new StubHandler((_, token) => Task.FromCanceled<HttpResponseMessage>(token)));
        var cancelled = await cancelledExecutor.ExecuteAsync(1, cancel.Token); Equal("Cancelled", cancelled.Outcome, "cancel terminal"); Equal(1, cancelled.GoogleAttempts, "no retry after cancel");
        Throws<ArgumentException>(() => RunCoordinator.Validate(new ProbeRequest { RetryCount = 6 }));
    }),
    ("Connection budget follows request timeout, not fixed five seconds", () => RunSync(() =>
    {
        foreach (var seconds in new[] { 3, 15, 30 })
        {
            using var executor = new GoogleProbeExecutor(new ProbeRequest { TimeoutSeconds = seconds });
            var clientField = typeof(GoogleProbeExecutor).GetField("client", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var handlerField = typeof(HttpMessageInvoker).GetField("_handler", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var handler = (SocketsHttpHandler)handlerField.GetValue(clientField.GetValue(executor))!;
            Equal(TimeSpan.FromSeconds(seconds), handler.ConnectTimeout, "connection timeout matches total request budget");
        }
    })),
    ("Network diagnostics classify failures without echoing secrets", () => RunSync(() =>
    {
        foreach (var category in new[] { HttpRequestError.NameResolutionError, HttpRequestError.ConnectionError,
            HttpRequestError.SecureConnectionError, HttpRequestError.ProxyTunnelError, HttpRequestError.UserAuthenticationError })
        {
            var text = GoogleProbeExecutor.DescribeFailure(new HttpRequestException(category, "fixture-secret-only"));
            True(text.Contains(category.ToString(), StringComparison.Ordinal), "category remains identifiable");
            True(!text.Contains("fixture-secret-only", StringComparison.Ordinal), "raw exception secret never echoed");
        }
        True(GoogleProbeExecutor.DescribeFailure(new HttpRequestException("fixture", null, HttpStatusCode.BadGateway)).Contains("502"), "exit HTTP code preserved");
    })),
    ("Exit IP fixture uses separate endpoint and validates IP", ExitIpFixture),
    ("Closed loopback proxy fails with no direct fallback", ClosedProxy),
    ("Pool imports ten supplied endpoints and deduplicates", PoolTenAndDuplicates),
    ("Pool whitelist response preserves pool and required IP", PoolWhitelist),
    ("Pool malformed text never becomes nodes", PoolMalformed),
    ("Pool rejects invalid sources before any fetch", PoolInvalidSources),
    ("Pool API fixture one GET preserves num and redacts query", PoolApiFixture),
    ("Pool accepts 2000 nodes without hidden count truncation", PoolCapacity),
    ("API batch twenty independent nodes and exits, bounded fixture", ApiBatchTwenty),
    ("API batch exit failure preserves Google HTTP200", ApiBatchExitFailure),
    ("API batch Google failure does not query exit", ApiBatchGoogleFailure),
    ("API batch cancellation retains every node identity", ApiBatchCancel),
    ("Pool latest extraction never supplements stale nodes", PoolLatestOnly),
    ("API batch validates count and protocol", () => RunSync(() =>
    {
        Throws<ArgumentException>(() => RunCoordinator.Validate(new ProbeRequest { Count = 2, ProxyNodes = [new() { Address = "192.0.2.1:8000" }] }));
        Throws<ArgumentException>(() => RunCoordinator.Validate(new ProbeRequest { ProxyNodes = [new() { ProxyKind = ProxyKind.Direct, Address = "192.0.2.1:8000" }] }));
        Throws<ArgumentException>(() => new ProxyBatchExecutor(new ProbeRequest { ProxyNodes = [new() { Address = "http://user:secret@192.0.2.1:8000" }] }));
    }))
};

var failed = 0;
tests.AddRange(DevicePoolTests.Cases());
tests.AddRange(DeviceLifecycleTests.Cases());
tests.AddRange(DevicePersistenceTests.Cases());
tests.AddRange(DeferredDeviceIsolationTests.Cases());
tests.AddRange(ExportResilienceTests.Cases());
tests.AddRange(RequestStageTests.Cases());
tests.AddRange(AccountSkipTests.Cases());
tests.AddRange(UploadEncodingTests.Cases());
tests.AddRange(SoftwareErrorTests.Cases());
tests.AddRange(PreviewTests.Cases());
tests.AddRange(CategoryCacheTests.Cases());
tests.AddRange(AppleProtocolTests.Cases());
tests.AddRange(TimeoutRecoveryTests.Cases());
tests.AddRange(Ec22404RetryTests.Cases());
tests.AddRange(ActionUnavailableRetryTests.Cases());
tests.AddRange(RawReasonPolicyTests.Cases());
tests.AddRange(BugfixRegressionTests.Cases());
tests.AddRange(DeviceInventoryTests.Cases());
tests.AddRange(ProxyArchitectureTests.Cases());
tests.AddRange(OrderedCommitTests.Cases());
Console.WriteLine("Node offline tests; scheduler peaks below are fixture observations, NOT Google/network acceptance.");
foreach (var (name, run) in tests)
{
    var clock = Stopwatch.StartNew();
    try
    {
        // The300k-row fixture now includes durable SQLite credentials/results, not only RAM/binary indexes.
        // Keep all other fixture budgets unchanged; record the bulk duration rather than assuming SSD speed.
        var budget=name=="File registration does not preload; validation starts the bounded100k reader"?90:15;
        await run().WaitAsync(TimeSpan.FromSeconds(budget));
        Console.WriteLine($"PASS {name} ({clock.ElapsedMilliseconds}ms)");
    }
    catch (Exception error)
    {
        failed++;
        Console.WriteLine($"FAIL {name}: {error.GetType().Name}: {error.Message}");
        Console.Error.WriteLine(error);
    }
}
Console.WriteLine($"RESULT total={tests.Count} passed={tests.Count - failed} failed={failed}");
return failed == 0 ? 0 : 1;

static Task RunSync(Action action) { action(); return Task.CompletedTask; }
static void True(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
static void Equal<T>(T expected, T actual, string message)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{message}: expected {expected}, observed {actual}");
}
static void Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
static async Task<RunSnapshot> WaitFor(RunCoordinator coordinator, Func<RunSnapshot, bool> predicate)
{
    var clock = Stopwatch.StartNew();
    while (clock.Elapsed < TimeSpan.FromSeconds(10))
    {
        var snapshot = coordinator.Snapshot();
        if (snapshot is not null && predicate(snapshot)) return snapshot;
        await Task.Delay(5);
    }
    throw new TimeoutException("Coordinator did not reach expected state: " + System.Text.Json.JsonSerializer.Serialize(coordinator.Snapshot()));
}
static async Task<DataFileView> WaitFile(DataFileWorkspace lab, string owner, string id,int timeoutSeconds=20)
{
    var deadline = Stopwatch.StartNew();
    while (deadline.Elapsed < TimeSpan.FromSeconds(timeoutSeconds))
    {
        var view = lab.Get(owner, id);
        if (view.State != "Running") return view;
        await Task.Delay(10);
    }
    throw new TimeoutException("file fixture did not finish");
}
static async Task SchedulerBounded(int degree, int count)
{
    var gate = new GatedExecutor(degree);
    var coordinator = new RunCoordinator(_ => gate);
    coordinator.Start(new ProbeRequest { Concurrency = degree, Count = count, CheckExitIp = false });
    await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var running = coordinator.Snapshot()!;
    Equal(degree, running.InFlight, "fixture simultaneous entered work");
    Equal(degree, running.PeakInFlight, "fixture coordinator peak");
    True(running.InFlight <= degree && running.Pending >= 0, "bounded counts");
    gate.Release.TrySetResult();
    var terminal = await WaitFor(coordinator, s => s.Results.Count == count && s.InFlight == 0);
    Equal(count, terminal.Succeeded, "all fixture successes");
    Equal(count, terminal.Results.Select(r => r.Index).Distinct().Count(), "exactly one terminal result per index");
    Equal(0, terminal.Pending, "no queued work remains");
    True(terminal.PeakInFlight <= degree, "never exceeds configured bound");
    True(terminal.Logs.Count <= 1000, "bounded recent log");
    Console.WriteLine($"  FIXTURE total={count} configured={degree} observedPeak={terminal.PeakInFlight} hostPid={terminal.HostPid} terminal={terminal.Results.Count}");
}
static async Task SchedulerCancel(int degree, int count)
{
    var gate = new GatedExecutor(degree);
    var coordinator = new RunCoordinator(_ => gate);
    coordinator.Start(new ProbeRequest { Concurrency = degree, Count = count, CheckExitIp = false });
    await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    coordinator.Cancel();
    var terminal = await WaitFor(coordinator, s => s.Results.Count == count && s.InFlight == 0);
    Equal(count, terminal.Cancelled, "all waiting and in-flight cancelled");
    Equal(0, terminal.Pending, "cancelled queue drained to terminal");
    Equal(count, terminal.Results.Select(r => r.Index).Distinct().Count(), "cancel unique results");
    Equal(0, terminal.Succeeded, "no gated work completed before cancellation");
}
static async Task SchedulerIdempotence()
{
    var gate = new GatedExecutor(1);
    var factoryCalls = 0;
    var coordinator = new RunCoordinator(_ => { Interlocked.Increment(ref factoryCalls); return gate; });
    var request = new ProbeRequest { RunId = "fixture-idempotence", CheckExitIp = false };
    coordinator.Start(request);
    await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Equal(request.RunId, coordinator.Start(request).RunId, "same run id reuses active batch");
    Equal(1, factoryCalls, "no duplicate executor from repeat start");
    Throws<InvalidOperationException>(() => coordinator.Start(request with { RunId = "fixture-other" }));
    gate.Release.TrySetResult();
    await WaitFor(coordinator, s => s.Results.Count == 1 && s.InFlight == 0);
}
static async Task GoogleStatuses()
{
    foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.Redirect, HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError })
    {
        using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("<html>normal fixture</html>") }));
        using var executor = new GoogleProbeExecutor(new ProbeRequest { CheckExitIp = false }, handler);
        var result = await executor.ExecuteAsync(1, CancellationToken.None);
        Equal((int)status, result.StatusCode!.Value, "literal fixture status retained");
        Equal(status == HttpStatusCode.OK, result.Outcome == "Success", "success classification");
        Equal(1, handler.Calls, "no automatic retries");
    }
}
static async Task GoogleChallenge()
{
    using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent("<html>Our systems have detected unusual traffic from your computer network. /sorry/ captcha</html>")
    }));
    using var executor = new GoogleProbeExecutor(new ProbeRequest { CheckExitIp = false }, handler);
    var result = await executor.ExecuteAsync(1, CancellationToken.None);
    True(result.Outcome != "Success", "challenge must not be reported as success");
}
static async Task GoogleBoundedBody()
{
    var body = new CountingStream(new byte[1_000_000]);
    using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new DirectStreamContent(body) }));
    using var executor = new GoogleProbeExecutor(new ProbeRequest { CheckExitIp = false }, handler);
    var result = await executor.ExecuteAsync(1, CancellationToken.None);
    Equal("Success", result.Outcome, "large regular sample remains eligible");
    True(body.BytesRead <= 65_536, $"decompressed sample bounded to64KiB, observed={body.BytesRead}");
    True(body.WasDisposed, "response body disposed after sample cap");
    Console.WriteLine($"  BOUNDED_SAMPLE actualStreamBytesRead={body.BytesRead} maximum=65536 disposed={body.WasDisposed}");
}
static async Task ExitIpFixture()
{
    using var handler = new StubHandler((request, _) =>
    {
        Equal("api.ipify.org", request.RequestUri!.Host, "exit endpoint");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ip\":\"203.0.113.9\"}", Encoding.UTF8, "application/json") });
    });
    using var executor = new GoogleProbeExecutor(new ProbeRequest(), handler);
    Equal("203.0.113.9", await executor.ReadExitIpAsync(CancellationToken.None), "parsed fixture documentation IP");
    Equal(1, handler.Calls, "one exit lookup, no retries");
}
static async Task ClosedProxy()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    using var executor = new GoogleProbeExecutor(new ProbeRequest
    {
        ProxyKind = ProxyKind.Http, ProxyAddress = $"http://127.0.0.1:{port}", TimeoutSeconds = 5, CheckExitIp = false
    });
    var result = await executor.ExecuteAsync(1, CancellationToken.None);
    True(result.Outcome != "Success", "closed explicitly selected proxy cannot return direct success");
    Console.WriteLine($"  CLOSED_LOOPBACK_PROXY outcome={result.Outcome} status={result.StatusCode?.ToString() ?? "none"}");
}

static string TenNodes() => string.Join('\n', new[] { 8546, 8610, 8625, 8641, 8694, 8754, 8768, 8810, 8818, 8837 }
    .Select(port => $"137.184.119.209:{port}"));

static async Task PoolTenAndDuplicates()
{
    using var service = new ProxyPoolService(new StubHandler((_, _) => throw new InvalidOperationException("Text import must never fetch.")));
    var request = new ProxyPoolImportRequest { Text = TenNodes(), ProxyKind = ProxyKind.Http };
    var first = await service.ImportAsync(request);
    Equal("Imported", first.Outcome, "ten-node text import outcome");
    Equal(10, first.Added, "ten-node import count");
    Equal(10, first.Total, "ten-node pool total");
    Equal(0, first.InvalidLines, "all supplied fixture lines valid");
    Equal("137.184.119.209:8546", first.Nodes[0].Address, "first address retained");
    Equal("137.184.119.209:8837", first.Nodes[^1].Address, "last address retained");
    var duplicate = await service.ImportAsync(request);
    Equal(0, duplicate.Added, "duplicate import adds zero");
    Equal(10, duplicate.Duplicates, "duplicate count");
    Equal(10, duplicate.Total, "duplicates cannot grow pool");
}

static async Task PoolWhitelist()
{
    using var service = new ProxyPoolService(new StubHandler((_, _) => throw new InvalidOperationException("Text import must never fetch.")));
    await service.ImportAsync(new ProxyPoolImportRequest { Text = TenNodes() });
    var before = service.Snapshot().Nodes.Select(node => node.Address).ToArray();
    var result = await service.ImportAsync(new ProxyPoolImportRequest { Text = "{\"code\":403,\"msg\":\"白名单不存在，请添加103.151.173.96\"}" });
    Equal("WhitelistRequired", result.Outcome, "whitelist error classification");
    Equal("103.151.173.96", result.RequiredIp, "literal required whitelist IP");
    Equal(0, result.Added, "whitelist text never added as proxy");
    True(before.SequenceEqual(service.Snapshot().Nodes.Select(node => node.Address)), "existing pool retained byte-for-byte addresses");
}

static async Task PoolMalformed()
{
    using var service = new ProxyPoolService(new StubHandler((_, _) => throw new InvalidOperationException("Text import must never fetch.")));
    var result = await service.ImportAsync(new ProxyPoolImportRequest { Text = "not-a-node\n127.0.0.1:0\nhttp://user:password@137.184.119.209:8546" });
    Equal("Malformed", result.Outcome, "malformed import classification");
    Equal(0, result.Added, "malformed text adds none");
    Equal(3, result.InvalidLines, "invalid lines counted");
    Equal(0, service.Snapshot().Nodes.Count, "malformed text leaves pool empty");
    await ThrowsAsync<ArgumentException>(() => service.ImportAsync(new ProxyPoolImportRequest { Text = TenNodes(), SourceUrl = "http://usapi.udealproxy.com:7777/iplist?num=10" }));
}

static async Task PoolInvalidSources()
{
    using var handler = new StubHandler((_, _) => throw new InvalidOperationException("Invalid source must fail before network."));
    using var service = new ProxyPoolService(handler);
    foreach (var source in new[]
    {
        "not-an-absolute-url", "http://alice:secret@usapi.udealproxy.com:7777/iplist?num=10",
        "http://usapi.udealproxy.com:7777/iplist?num=10#fragment", "file:///iplist"
    }) await ThrowsAsync<ArgumentException>(() => service.ImportAsync(new ProxyPoolImportRequest { SourceUrl = source }));
    Equal(0, handler.Calls, "invalid sources issue zero GET requests");
}

static async Task PoolApiFixture()
{
    const string secret = "fixture-secret-NEVER-LOG";
    const string source = "https://tenant.proxy.example:9443/custom/extract?num=10&token=" + secret + "&format=txt";
    using var handler = new StubHandler((message, _) =>
    {
        Equal(HttpMethod.Get, message.Method, "API uses GET");
        Equal(source, message.RequestUri!.OriginalString, "API URL and num query unchanged");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(TenNodes()) });
    });
    using var service = new ProxyPoolService(handler);
    var result = await service.ImportAsync(new ProxyPoolImportRequest { SourceUrl = source });
    Equal(1, handler.Calls, "exactly one API request, no retries or quantity edits");
    Equal(10, result.Added, "API response parsed into ten nodes");
    var visible = System.Text.Json.JsonSerializer.Serialize(result) + System.Text.Json.JsonSerializer.Serialize(service.Snapshot());
    True(!visible.Contains(secret, StringComparison.Ordinal) && !visible.Contains(source, StringComparison.Ordinal), "source credential query absent from results/snapshot");
}

static async Task PoolCapacity()
{
    using var service = new ProxyPoolService(new StubHandler((_, _) => throw new InvalidOperationException("Text import must never fetch.")));
    var text = string.Join('\n', Enumerable.Range(1, 2000).Select(index => $"137.184.119.209:{10_000 + index}"));
    var result = await service.ImportAsync(new ProxyPoolImportRequest { Text = text });
    Equal(2000, result.Added, "all extracted nodes added");
    Equal(2000, result.Total, "no hidden 200-node count cap");
    Equal(2000, result.LatestNodes.Count, "fresh batch is not truncated");
    Equal(0, result.Skipped, "no nodes skipped for old cap");
    True(!result.LimitReached, "no count-cap condition");
    Equal(2000, service.Snapshot().Nodes.Select(node => node.Address).Distinct().Count(), "pool entries unique");
}

static ProbeRequest ApiBatchRequest(int count) => new()
{
    Count = count, Concurrency = count, CheckExitIp = false,
    ProxyNodes = Enumerable.Range(1, count).Select(i => new ProxyPoolNode { ProxyKind = ProxyKind.Http, Address = "192.0.2.1:" + (8000 + i) }).ToList()
};
static GoogleProbeExecutor BatchFixtureExecutor(ProxyPoolNode node, HttpMessageHandler handler) => new(
    new ProbeRequest { ProxyKind = node.ProxyKind, ProxyAddress = node.Address, CheckExitIp = false }, handler);
static async Task ApiBatchTwenty()
{
    var request = ApiBatchRequest(20);
    request = request with { ProxyKind = ProxyKind.Socks5, ProxyNodes = request.ProxyNodes.Select(node => node with { ProxyKind = ProxyKind.Socks5 }).ToList() };
    var entered = 0; var calls = 0;
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var coordinator = new RunCoordinator(settings => new ProxyBatchExecutor(settings, node =>
        BatchFixtureExecutor(node, new StubHandler(async (message, token) =>
        {
            Interlocked.Increment(ref calls);
            if (message.RequestUri!.Host == "www.google.com")
            {
                if (Interlocked.Increment(ref entered) == 20) ready.TrySetResult();
                await release.Task.WaitAsync(token);
                return new(HttpStatusCode.OK) { Content = new StringContent("<html>fixture</html>") };
            }
            var index = int.Parse(node.Address.Split(':')[1]) - 8000;
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"ip\":\"203.0.113." + index + "\"}") };
        }))));
    coordinator.Start(request);
    await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Equal(20, coordinator.Snapshot()!.InFlight, "twenty fixture node checks concurrently entered");
    request.ProxyNodes.Clear(); // Caller mutation must not change queued routes or snapshots.
    Equal(20, coordinator.Snapshot()!.ProxyNodes.Count, "frozen request node list");
    release.TrySetResult();
    var result = await WaitFor(coordinator, s => s.State == "Completed");
    Equal(20, result.Succeeded, "twenty successful node checks");
    Equal(20, result.Results.Select(r => r.ProxyAddress).Distinct().Count(), "twenty independent entries");
    Equal(20, result.Results.Select(r => r.ExitIp).Distinct().Count(), "twenty independently returned exit addresses");
    True(result.Results.All(result => result.ProxyKind == ProxyKind.Socks5), "all API batch routes remain SOCKS5");
    Equal(40, calls, "one Google and one ipify call per successful node, no retry");
    Console.WriteLine($"  NODE_BATCH_FIXTURE nodes=20 observedNodePeak={result.PeakInFlight} calls={calls}; not real Google evidence");
}
static async Task ApiBatchExitFailure()
{
    var calls = 0;
    using var executor = new ProxyBatchExecutor(ApiBatchRequest(1), node => BatchFixtureExecutor(node,
        new StubHandler((message, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(message.RequestUri!.Host == "www.google.com" ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable)
            { Content = new StringContent("fixture") });
        })));
    var result = await executor.ExecuteAsync(1, CancellationToken.None);
    Equal("ExitIpFailed", result.Outcome, "independent exit failure classification");
    Equal(200, result.StatusCode!.Value, "Google HTTP200 retained");
    True(result.ExitIp.Length == 0 && result.ExitIpError.Length > 0, "no invented exit IP");
    Equal(2, calls, "no retry of failed exit request");
}
static async Task ApiBatchGoogleFailure()
{
    var calls = 0;
    using var executor = new ProxyBatchExecutor(ApiBatchRequest(1), node => BatchFixtureExecutor(node,
        new StubHandler((_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("fixture") }); })));
    var result = await executor.ExecuteAsync(1, CancellationToken.None);
    Equal("GoogleFailed", result.Outcome, "Google failure classification"); Equal(502, result.StatusCode!.Value, "Google status retained");
    Equal(1, calls, "failed Google skips ipify and does not retry");
}
static async Task ApiBatchCancel()
{
    // Repeat this pure in-memory race fixture; no network or artificial network-peak delay.
    for (var repetition = 0; repetition < 20; repetition++)
    {
    var entered = 0;
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var coordinator = new RunCoordinator(settings => new ProxyBatchExecutor(settings, node => BatchFixtureExecutor(node,
        new StubHandler(async (_, token) =>
        {
            if (Interlocked.Increment(ref entered) == 20) ready.TrySetResult();
            await blocked.Task.WaitAsync(token);
            return new(HttpStatusCode.OK) { Content = new StringContent("fixture") };
        }))));
    coordinator.Start(ApiBatchRequest(20)); await ready.Task.WaitAsync(TimeSpan.FromSeconds(5)); coordinator.Cancel();
    var result = await WaitFor(coordinator, s => s.State == "Cancelled");
    Equal(20, result.Cancelled, "twenty cancelled node terminal results");
    Equal(20, result.Results.Select(r => r.ProxyAddress).Distinct().Count(), "cancelled routes not collapsed to Direct");
    }
}
static async Task PoolLatestOnly()
{
    using var pool = new ProxyPoolService();
    await pool.ImportAsync(new() { Text = "192.0.2.1:8001\n192.0.2.1:8002", ProxyKind = ProxyKind.Http });
    var next = await pool.ImportAsync(new() { Text = "192.0.2.2:9001\n192.0.2.2:9002\n192.0.2.2:9001", ProxyKind = ProxyKind.Http });
    Equal(4, next.Total, "cumulative pool retained internally");
    Equal(2, next.LatestNodes.Count, "only fresh deduplicated response nodes selected");
    True(next.LatestNodes.All(node => node.Address.StartsWith("192.0.2.2:", StringComparison.Ordinal)), "stale nodes never supplement latest extraction");
}

sealed class GatedExecutor(int initialEntries) : IWorkExecutor
{
    private int entered;
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task<WorkExecutionResult> ExecuteAsync(int index, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref entered) >= initialEntries) Entered.TrySetResult();
        await Release.Task.WaitAsync(cancellationToken);
        return new WorkExecutionResult { Outcome = "Success", StatusCode = 200 };
    }
    public void Dispose() { }
}
sealed class PoolTestClock:TimeProvider
{
    private long ticks;public override long TimestampFrequency=>1000;public override long GetTimestamp()=>ticks;public override DateTimeOffset GetUtcNow()=>DateTimeOffset.UnixEpoch.AddMilliseconds(ticks);public void Advance(TimeSpan span)=>ticks+=(long)span.TotalMilliseconds;
}
sealed class MiniSocksServer:IAsyncDisposable
{
    private readonly TcpListener listener=new(IPAddress.Loopback,0);private readonly CancellationTokenSource stop=new();private readonly ConcurrentBag<Task> clients=[];private readonly Task accept;
    public string Address {get;}
    public MiniSocksServer()
    {
        listener.Start(4096);Address=$"127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        accept=Task.Run(async()=>{try{while(!stop.IsCancellationRequested){var client=await listener.AcceptTcpClientAsync(stop.Token);clients.Add(Task.Run(async()=>{using(client){var stream=client.GetStream();var hello=new byte[3];await stream.ReadExactlyAsync(hello,stop.Token);if(!hello.SequenceEqual(new byte[]{5,1,0}))throw new InvalidDataException("bad greeting");await stream.WriteAsync(new byte[]{5,0},stop.Token);var b=new byte[1];if(await stream.ReadAsync(b,stop.Token)>0)throw new InvalidDataException("unexpected CONNECT");}}));}}catch(OperationCanceledException){}});
    }
    public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await accept;try{await Task.WhenAll(clients);}catch(OperationCanceledException){}stop.Dispose();}
}
sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
{
    public int Calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Calls);
        return reply(request, cancellationToken);
    }
}
// This deliberately WRAPS MemoryStream instead of inheriting it. MemoryStream's
// Span<byte> overload may delegate to the byte[] overload; overriding/counting
// both on a subclass counted one physical read twice in the original fixture.
sealed class CountingStream(byte[] bytes) : Stream
{
    private readonly MemoryStream inner = new(bytes, writable: false);
    public long BytesRead { get; private set; }
    public bool WasDisposed { get; private set; }
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count); BytesRead += read; return read;
    }
    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer); BytesRead += read; return read;
    }
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Read(buffer.Span));
    }
    public override void Flush() => inner.Flush();
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { WasDisposed = true; if (disposing) inner.Dispose(); base.Dispose(disposing); }
}

// Expose the counting stream directly. If HttpContent tries to serialize/buffer
// it, fail the fixture instead of measuring a hidden buffering copy as a read.
sealed class DirectStreamContent(Stream stream) : HttpContent
{
    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult(stream);
    protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(stream);
    }
    protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
        throw new InvalidOperationException("Fixture content must not be serialized or buffered.");
    protected override bool TryComputeLength(out long length) { length = stream.Length; return true; }
    protected override void Dispose(bool disposing) { if (disposing) stream.Dispose(); base.Dispose(disposing); }
}
