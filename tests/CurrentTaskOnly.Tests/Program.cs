using System.Text.Json;
using Node.Contracts;
using Node.Engine;

// v30 contract: every task keeps writing its results.sqlite, but a fresh process
// never discovers, resumes or renders an earlier task. Progress can therefore
// never show a stale/odd percentage when the exe starts with data\tasks present.

var cases=new List<(string Name,Func<Task> Run)>();
void Add(string name,Func<Task> run)=>cases.Add((name,run));
Add("fresh process reports no current task even when data/tasks holds a Running manifest",async()=>
{
    var (data,input)=Fixture(4000);string id;
    using(var lab=new DataFileWorkspace(data))
    {
        var ready=lab.StartLocal("self",input,true);
        var job=lab.StartSimulation("self",ready.Id,new FileSimulationRequest{Concurrency=8,DelayMs=1,ValidateRowFormat=false});
        id=job.Id;
        await Until(()=>lab.Get("self",id).RowsCommitted>=50);
        lab.Cancel("self",id);
        await Until(()=>lab.Get("self",id).State!="Running");
    }
    // Rebuild exactly what a killed process leaves on disk: a Running manifest with
    // committed rows plus a legacy current.json pointer.
    var copy=data+"-crashed";CopyTree(data,copy);
    var manifest=Directory.EnumerateFiles(Path.Combine(copy,"tasks"),"job.json",SearchOption.AllDirectories).Single(path=>path.Contains(id,StringComparison.Ordinal));
    var node=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifest))!;
    node["view"]!["state"]="Running";
    File.WriteAllText(manifest,node.ToJsonString());
    var ownerRoot=Path.Combine(copy,"file-cache",Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("self"))));
    Directory.CreateDirectory(ownerRoot);
    File.WriteAllText(Path.Combine(ownerRoot,"current.json"),JsonSerializer.Serialize(id));
    using(var cold=new DataFileWorkspace(copy))
    {
        True(cold.Current("self") is null,"no historical task is adopted");
        Throws(()=>cold.Get("self",id),"任务不存在","a Running leftover is not resumable");
    }
    True(TaskDatabaseInspector.List(copy).Single(item=>item.Id==id).DatabaseRows>=50,"leftover rows stay in the database");
    Directory.Delete(copy,true);
    Directory.Delete(Path.GetDirectoryName(data)!,true);
});
Add("finished task keeps its database but is never reloaded into the window",async()=>
    {
        var (data,input)=Fixture(1500);
        string id,folder;
        using(var lab=new DataFileWorkspace(data))
        {
            var ready=lab.StartLocal("self",input,true);
            var job=await Done(lab,lab.StartSimulation("self",ready.Id,new FileSimulationRequest{Concurrency=8,DelayMs=1,ValidateRowFormat=false}).Id);
            id=job.Id;folder=Path.Combine(data,job.ResultDirectory);
            True(lab.Current("self")?.Id==id,"own process still sees its current task");
            True(TaskDatabaseInspector.List(data).Single(item=>item.Id==id).DatabaseRows==1500,"results.sqlite keeps every committed row");
        }
        using(var cold=new DataFileWorkspace(data))
        {
            True(cold.Current("self") is null,"restart shows nothing");
            Throws(()=>cold.Get("self",id),"任务不存在","restart cannot page an old task");
            var listed=TaskDatabaseInspector.List(data).Single(item=>item.Id==id);
            EqualNumber(1500,listed.DatabaseRows,"command line still sees the database");
            EqualText("Completed",listed.State,"state is read from the manifest, not resumed");
        }
        Directory.Delete(Path.GetDirectoryName(data)!,true);
});
Add("starting a new task drops the previous task from memory and from the catalogue",async()=>
    {
        var (data,input)=Fixture(900);
        using var lab=new DataFileWorkspace(data);
        var first=lab.StartLocal("self",input,true);
        var doneA=await Done(lab,lab.StartSimulation("self",first.Id,new FileSimulationRequest{Concurrency=8,DelayMs=1,ValidateRowFormat=false}).Id);
        var second=lab.StartLocal("self",input,true);
        var startedB=lab.StartSimulation("self",second.Id,new FileSimulationRequest{Concurrency=8,DelayMs=1,ValidateRowFormat=false});
        await Until(()=>lab.Get("self",startedB.Id).RowsCommitted>0);
        Throws(()=>lab.Get("self",doneA.Id),"任务不存在","previous task state is gone");
        True(lab.Current("self")?.Id==startedB.Id,"current task is the new one");
        await Done(lab,startedB.Id);
        Directory.Delete(Path.GetDirectoryName(data)!,true);
});
Add("clear-data removes run directories and in-memory state",async()=>
    {
        var (data,input)=Fixture(300);
        using var lab=new DataFileWorkspace(data);
        var ready=lab.StartLocal("self",input,true);
        var job=await Done(lab,lab.StartSimulation("self",ready.Id,new FileSimulationRequest{Concurrency=4,DelayMs=1,ValidateRowFormat=false}).Id);
        var cleared=lab.ClearData();
        True(cleared.ToString()!.Contains("cleared"),"clear acknowledged");
        True(lab.Current("self") is null,"no current task after clear");
        Throws(()=>lab.Get("self",job.Id),"任务不存在","task state removed");
        EqualNumber(0,Directory.GetDirectories(Path.Combine(data,"tasks")).Length,"task directories removed");
        True(File.Exists(input),"external source preserved");
        Directory.Delete(Path.GetDirectoryName(data)!,true);
});
Add("no history database is created any more",async()=>
    {
        var (data,input)=Fixture(50);
        using(var lab=new DataFileWorkspace(data))
        {
            var ready=lab.StartLocal("self",input,true);
            await Done(lab,lab.StartSimulation("self",ready.Id,new FileSimulationRequest{Concurrency=2,DelayMs=1,ValidateRowFormat=false}).Id);
        }
        True(!File.Exists(Path.Combine(data,"history.sqlite")),"history.sqlite is gone");
        True(TaskDatabaseInspector.List(data).Count==1,"task databases remain listable");
        Directory.Delete(Path.GetDirectoryName(data)!,true);
        return;
});

Add("stop, pick a new file, start again works and the stopped task is gone",async()=>
{
    var (data,input)=Fixture(1200);
    var second=Path.Combine(Path.GetDirectoryName(input)!,"second.txt");
    File.WriteAllLines(second,Enumerable.Range(1,900).Select(i=>$"second{i}@example.test----MockOnly{i}"));
    using var lab=new DataFileWorkspace(data);
    var readyA=lab.StartLocal("self",input,true);
    var jobA=lab.StartSimulation("self",readyA.Id,new FileSimulationRequest{Concurrency=8,DelayMs=25,ValidateRowFormat=false});
    await Until(()=>lab.Get("self",jobA.Id).RowsCommitted>0);
    lab.Cancel("self",jobA.Id);
    await Until(()=>lab.Get("self",jobA.Id).State!="Running");
    var stopped=lab.Get("self",jobA.Id);
    True(stopped.State is "Cancelled","stop reaches a terminal state");

    // pick the new file: a fresh registration is allowed once the task stopped
    var readyB=lab.StartLocal("self",second,true);
    EqualText("Ready",readyB.State,"new file registers after the stop");
    var startedB=lab.StartSimulation("self",readyB.Id,new FileSimulationRequest{Concurrency=8,DelayMs=1,ValidateRowFormat=false});
    var doneB=await Done(lab,startedB.Id);
    EqualNumber(900,doneB.RowsCommitted,"new task processed every row of the new file");
    True(doneB.Name=="second.txt","new task owns the new file");
    Throws(()=>lab.Get("self",jobA.Id),"任务不存在","the stopped task is no longer addressable");
    True(lab.Current("self")?.Id==startedB.Id,"current task is the new one");
    var listed=TaskDatabaseInspector.List(data).Select(item=>item.Name).ToArray();
    True(listed.Contains("second.txt"),"new task database present");
    True(listed.Contains(Path.GetFileName(input)),"stopped task database stays on disk for CLI export");
    Directory.Delete(Path.GetDirectoryName(data)!,true);
});

Add("picking a new file while a stop is still draining is refused, then allowed",async()=>
{
    var (data,input)=Fixture(3000);
    var second=Path.Combine(Path.GetDirectoryName(input)!,"second.txt");
    File.WriteAllLines(second,Enumerable.Range(1,20).Select(i=>$"second{i}@example.test----MockOnly{i}"));
    using var lab=new DataFileWorkspace(data);
    var readyA=lab.StartLocal("self",input,true);
    var jobA=lab.StartSimulation("self",readyA.Id,new FileSimulationRequest{Concurrency=8,DelayMs=60,ValidateRowFormat=false});
    await Until(()=>lab.Get("self",jobA.Id).RowsCommitted>0);
    lab.Cancel("self",jobA.Id);
    long CountManifests()=>Directory.GetDirectories(Path.Combine(data,"tasks"),"*",SearchOption.AllDirectories)
        .Count(path=>File.Exists(Path.Combine(path,"job.json")));
    var beforeRefusal=CountManifests();
    var refused=false;
    try{lab.StartLocal("self",second,true);}
    catch(InvalidOperationException error){refused=error.Message.Contains("running",StringComparison.OrdinalIgnoreCase)||error.Message.Contains("任务",StringComparison.Ordinal);}
    True(refused,"a draining stop keeps the gate closed and says so");
    await Until(()=>lab.Get("self",jobA.Id).State!="Running");
    var readyB=lab.StartLocal("self",second,true);
    var doneB=await Done(lab,lab.StartSimulation("self",readyB.Id,new FileSimulationRequest{Concurrency=4,DelayMs=1,ValidateRowFormat=false}).Id);
    EqualNumber(20,doneB.RowsCommitted,"retry after the stop finishes processes the new file");
    True(CountManifests()>beforeRefusal,"the retry after the stop registered normally");
    Directory.Delete(Path.GetDirectoryName(data)!,true);
});

Add("two files picked in a row: only the last one starts, no half-registered task survives",async()=>
{
    var (data,input)=Fixture(200);
    var root=Path.GetDirectoryName(input)!;
    var second=Path.Combine(root,"second.txt");File.WriteAllLines(second,Enumerable.Range(1,60).Select(i=>$"second{i}@example.test----MockOnly{i}"));
    var third=Path.Combine(root,"third.txt");File.WriteAllLines(third,Enumerable.Range(1,30).Select(i=>$"third{i}@example.test----MockOnly{i}"));
    using var lab=new DataFileWorkspace(data);
    var firstReady=lab.StartLocal("self",input,true);
    var secondReady=lab.StartLocal("self",second,true);
    var started=lab.StartSimulation("self",secondReady.Id,new FileSimulationRequest{Concurrency=4,DelayMs=1,ValidateRowFormat=false});
    var done=await Done(lab,started.Id);
    EqualNumber(60,done.RowsCommitted,"only the last picked file is validated");
    Throws(()=>lab.Get("self",firstReady.Id),"任务不存在","the earlier registration was dropped");
    True(lab.Current("self")?.Id==started.Id,"current task is the started one");
    var names=TaskDatabaseInspector.List(data).Select(item=>item.Name).ToArray();
    True(names.Contains("second.txt")&&!names.Contains("third.txt"),"unstarted picks leave no task database");
    Directory.Delete(root,true);
});


Add("re-running a stopped task goes through a fresh registration, not the old one",async()=>
{
    var (data,input)=Fixture(800);
    using var lab=new DataFileWorkspace(data);
    var ready=lab.StartLocal("self",input,true);
    var job=lab.StartSimulation("self",ready.Id,new FileSimulationRequest{Concurrency=8,DelayMs=20,ValidateRowFormat=false});
    await Until(()=>lab.Get("self",job.Id).RowsCommitted>0);
    lab.Cancel("self",job.Id);
    await Until(()=>lab.Get("self",job.Id).State!="Running");
    // The window's "start" button on a stopped task calls /files/{id}/repeat first;
    // that must build a NEW registration instead of resuming the stopped one.
    Throws(()=>lab.StartSimulation("self",job.Id,new FileSimulationRequest{Concurrency=2,DelayMs=1}),"历史/已启动任务","a started task cannot be validated twice");
    var again=lab.PrepareAgain("self",job.Id);
    EqualText("Ready",again.State,"repeat produces a fresh registration");
    True(again.Id!=job.Id,"repeat does not reuse the stopped task id");
    var rerun=await Done(lab,lab.StartSimulation("self",again.Id,new FileSimulationRequest{Concurrency=8,DelayMs=1,ValidateRowFormat=false}).Id);
    EqualNumber(800,rerun.RowsCommitted,"the restarted run processes the whole file");
    Throws(()=>lab.Get("self",job.Id),"任务不存在","the stopped task is dropped once the new run starts");
    True(lab.Current("self")?.Id==rerun.Id,"current task is the re-run");
    Directory.Delete(Path.GetDirectoryName(data)!,true);
});


Add("terminal state releases SQLite and result handles before new task admission",async()=>
{
    var (data,input)=Fixture(100);
    using(var lab=new DataFileWorkspace(data))
    {
        for(var attempt=0;attempt<3;attempt++)
        {
            var ready=lab.StartLocal("self",input,true);
            var done=await Done(lab,lab.StartSimulation("self",ready.Id,new FileSimulationRequest{Concurrency=4,DelayMs=1,ValidateRowFormat=false}).Id);
            foreach(var name in new[]{"results.sqlite","rows.bin"})
            {
                using var exclusive=new FileStream(Path.Combine(data,done.ResultDirectory,name),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                True(exclusive.Length>0,"terminal task releases "+name);
            }
            EqualNumber(100,TaskDatabaseInspector.List(data).Single(item=>item.Id==done.Id).DatabaseRows,"completed database remains readable for CLI export");
        }
    }
    Directory.Delete(Path.GetDirectoryName(data)!,true);
});

var results=new List<object>();var failed=0;
foreach(var (name,run) in cases)
{
    try{await run();results.Add(new{name,passed=true});Console.WriteLine("PASS "+name);}
    catch(Exception error){failed++;results.Add(new{name,passed=false,error=error.GetType().Name+": "+error.Message});Console.WriteLine("FAIL "+name+" :: "+error.GetType().Name+": "+error.Message);}
}
Console.WriteLine(JsonSerializer.Serialize(new{allPassed=failed==0,total=cases.Count,externalRequests=0,cases=results}));
return failed==0?0:1;

static (string Data,string Input) Fixture(int rows)
{
    var root=Path.Combine(Path.GetTempPath(),"v30-current-only-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
    var input=Path.Combine(root,"fixture.txt");
    File.WriteAllLines(input,Enumerable.Range(1,rows).Select(i=>$"fixture{i}@example.test----MockOnly{i}"));
    return (Path.Combine(root,"data"),input);
}
static void CopyTree(string source,string destination)
{
    Directory.CreateDirectory(destination);
    foreach(var directory in Directory.EnumerateDirectories(source,"*",SearchOption.AllDirectories))
        Directory.CreateDirectory(directory.Replace(source,destination,StringComparison.Ordinal));
    foreach(var file in Directory.EnumerateFiles(source,"*",SearchOption.AllDirectories))
    {
        var target=file.Replace(source,destination,StringComparison.Ordinal);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(file,target,true);
    }
}
static async Task<DataFileView> Done(DataFileWorkspace lab,string id)
{
    await Until(()=>lab.Get("self",id).State is "Completed" or "Failed" or "Cancelled");
    var view=lab.Get("self",id);
    if(view.State!="Completed")throw new InvalidOperationException("task did not complete: "+view.State+" "+view.Error);
    return view;
}
static async Task Until(Func<bool> condition,int seconds=60)
{
    var end=DateTime.UtcNow.AddSeconds(seconds);
    while(!condition()){if(DateTime.UtcNow>end)throw new TimeoutException("condition not reached");await Task.Delay(10);}
}
static void True(bool value,string message){if(!value)throw new InvalidOperationException(message);}
static void EqualNumber(long expected,long actual,string message){if(expected!=actual)throw new InvalidOperationException($"{message}: expected {expected} got {actual}");}
static void EqualText(string expected,string actual,string message){if(expected!=actual)throw new InvalidOperationException($"{message}: expected {expected} got {actual}");}
static void Throws(Action action,string contains,string message)
{
    try{action();}catch(InvalidOperationException error){if(!error.Message.Contains(contains,StringComparison.Ordinal))throw new InvalidOperationException($"{message}: unexpected text {error.Message}");return;}
    throw new InvalidOperationException(message+": no exception");
}
