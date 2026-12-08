using System.IO.Compression;
using System.Text.Json;
using Node.Contracts;
using Node.Engine;

// v31 contract: exporting "all" lets the operator drop whole categories from the
// bundle (for example NotExists). The package must contain exactly what was asked
// for, the persisted export view must record the exclusion, and an empty result
// must be refused instead of publishing an empty ZIP.

var cases=new List<(string Name,Func<Task> Run)>();
void Add(string name,Func<Task> run)=>cases.Add((name,run));
Add("bundle without exclusion keeps every active category",async()=>
{
    var (data,input)=await Fixture(600);
    using var lab=new DataFileWorkspace(data);
    var ready=lab.StartLocal("self",input,true);
    var job=await Done(lab,lab.StartSimulation("self",ready.Id,new FileSimulationRequest{Concurrency=8,DelayMs=1,ValidateRowFormat=false,SuccessPercent=20}).Id);
    var active=Active(job);
    True(active.Length>1,"fixture needs several categories: "+string.Join(',',active));
    var export=await Export(lab,job.Id,"all","accountPasswordBundle",null);
    EqualNumber(job.RowsCommitted,export.TotalRows,"total rows cover every active category");
    var entries=Entries(lab,export);
    foreach(var category in active)True(entries.Any(name=>name.Contains(Chinese(category))),"missing category entry "+category);
    EqualText("",export.Excluded,"nothing excluded");
    Directory.Delete(Path.GetDirectoryName(data)!,true);
});
Add("excluding NotExists removes exactly that entry and its rows",async()=>
{
    var (data,input)=await Fixture(600);
    using var lab=new DataFileWorkspace(data);
    var ready=lab.StartLocal("self",input,true);
    var job=await Done(lab,lab.StartSimulation("self",ready.Id,new FileSimulationRequest{Concurrency=8,DelayMs=1,ValidateRowFormat=false,SuccessPercent=20}).Id);
    var dropped=job.Counts.GetValueOrDefault("NotExists");
    True(dropped>0,"fixture needs NotExists rows");
    True(Active(job).Length>2,"fixture needs several categories");
    var export=await Export(lab,job.Id,"all","accountPasswordBundle",["NotExists"]);
    EqualText("Completed",export.State,"export completed");
    EqualText("NotExists",export.Excluded,"exclusion persisted on the view");
    EqualNumber(job.RowsCommitted-dropped,export.TotalRows,"dropped category rows are not counted");
    var entries=Entries(lab,export);
    True(entries.All(name=>!name.Contains(Chinese("NotExists"))),"NotExists entry must be absent");
    True(entries.Any(name=>name.Contains(Chinese("PasswordCorrect"))),"other categories stay");
    var persisted=lab.GetExport("self",export.Id);
    EqualText("NotExists",persisted.Excluded,"manifest keeps the exclusion after reload");
    Directory.Delete(Path.GetDirectoryName(data)!,true);
});
Add("excluding down to a single category yields a plain TXT, not a ZIP",async()=>
{
    var (data,input)=await Fixture(600);
    using var lab=new DataFileWorkspace(data);
    var ready=lab.StartLocal("self",input,true);
    var job=await Done(lab,lab.StartSimulation("self",ready.Id,new FileSimulationRequest{Concurrency=8,DelayMs=1,ValidateRowFormat=false,SuccessPercent=20}).Id);
    var correct=job.Counts.GetValueOrDefault("PasswordCorrect");
    True(correct>0,"fixture needs PasswordCorrect rows");
    var all=Active(job);
    True(all.Length>1,"fixture needs several categories");
    var dropped=all.Where(item=>item!="PasswordCorrect").ToArray();
    var export=await Export(lab,job.Id,"all","accountPasswordBundle",dropped);
    EqualText("Completed",export.State,"export completed");
    True(!export.Name.EndsWith(".zip",StringComparison.OrdinalIgnoreCase),"single kept category is a TXT");
    EqualNumber(correct,export.TotalRows,"only the kept category is exported");
    var text=await File.ReadAllTextAsync(lab.ExportDownloadPath("self",export.Id));
    EqualNumber(correct,text.Split("\r\n",StringSplitOptions.RemoveEmptyEntries).Length,"every kept credential line is present");
    Directory.Delete(Path.GetDirectoryName(data)!,true);
});
Add("excluding every category is refused before any package is built",async()=>
{
    var (data,input)=await Fixture(400);
    using var lab=new DataFileWorkspace(data);
    var ready=lab.StartLocal("self",input,true);
    var job=await Done(lab,lab.StartSimulation("self",ready.Id,new FileSimulationRequest{Concurrency=8,DelayMs=1,ValidateRowFormat=false,SuccessPercent=20}).Id);
    var all=Active(job);
    True(all.Length>1,"fixture needs several categories");
    var foldersBefore=Directory.GetDirectories(data,"*",SearchOption.AllDirectories).Length;
    Throws(()=>lab.StartExport("self",job.Id,"all","accountPasswordBundle",all),"已排除全部分类","all categories excluded");
    EqualNumber(foldersBefore,Directory.GetDirectories(data,"*",SearchOption.AllDirectories).Length,"refused export creates no orphan directories");
    var unknown=false;
    try{lab.StartExport("self",job.Id,"all","accountPasswordBundle",["NotACategory"]);}
    catch(ArgumentException error){unknown=error.Message.Contains("未知的导出分类",StringComparison.Ordinal);}
    True(unknown,"unknown category names are rejected");
    EqualNumber(foldersBefore,Directory.GetDirectories(data,"*",SearchOption.AllDirectories).Length,"invalid category creates no directories");
    var retry=await Export(lab,job.Id,"all","accountPasswordBundle",null);
    EqualText("Completed",retry.State,"rejected selection releases the export gate");
    Directory.Delete(Path.GetDirectoryName(data)!,true);
});
Add("a single-category export ignores the exclusion list",async()=>
{
    var (data,input)=await Fixture(300);
    using var lab=new DataFileWorkspace(data);
    var ready=lab.StartLocal("self",input,true);
    var job=await Done(lab,lab.StartSimulation("self",ready.Id,new FileSimulationRequest{Concurrency=8,DelayMs=1,ValidateRowFormat=false,SuccessPercent=20}).Id);
    var correct=job.Counts.GetValueOrDefault("PasswordCorrect");
    True(correct>0,"fixture needs PasswordCorrect rows");
    var export=await Export(lab,job.Id,"PasswordCorrect","accountPasswordBundle",["PasswordCorrect"]);
    EqualText("Completed",export.State,"single-category export still runs");
    EqualNumber(correct,export.TotalRows,"explicit single category is not filtered away");
    Directory.Delete(Path.GetDirectoryName(data)!,true);
});

Add("exclusions are trimmed and deduplicated before persistence",async()=>
{
    var (data,input)=await Fixture(300);
    using var lab=new DataFileWorkspace(data);
    var ready=lab.StartLocal("self",input,true);
    var job=await Done(lab,lab.StartSimulation("self",ready.Id,new FileSimulationRequest{Concurrency=8,DelayMs=1,ValidateRowFormat=false,SuccessPercent=20}).Id);
    var export=await Export(lab,job.Id,"all","accountPasswordBundle",[" NotExists, NotExists ","NotExists",""]);
    EqualText("Completed",export.State,"normalized exclusion completed");
    EqualText("NotExists",export.Excluded,"canonical exclusion persisted once");
    EqualNumber(job.RowsCommitted-job.Counts.GetValueOrDefault("NotExists"),export.TotalRows,"duplicate exclusions do not subtract twice");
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

static async Task<(string Data,string Input)> Fixture(int rows)
{
    var root=Path.Combine(Path.GetTempPath(),"v31-export-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
    var input=Path.Combine(root,"fixture.txt");
    File.WriteAllLines(input,Enumerable.Range(1,rows).Select(i=>$"fixture{i}@example.test----MockOnly{i}"));
    return (Path.Combine(root,"data"),input);
}
static string[] Active(DataFileView view)=>new[]{"PasswordCorrect","PasswordIncorrect","NotActivated","Locked","TwoFactor","NotExists","Timeout","Other"}
    .Where(item=>view.Counts.GetValueOrDefault(item)>0).ToArray();
static string Chinese(string category)=>category switch
{
    "PasswordCorrect"=>"密码正确","PasswordIncorrect"=>"密码错误","NotActivated"=>"未激活","Locked"=>"锁定",
    "TwoFactor"=>"双重验证","NotExists"=>"不存在","Timeout"=>"超时","Other"=>"其他",_=>category
};
static string[] Entries(DataFileWorkspace lab,FileExportView export)
{
    var path=lab.ExportDownloadPath("self",export.Id);
    using var archive=ZipFile.OpenRead(path);
    return archive.Entries.Select(entry=>entry.FullName).ToArray();
}
static async Task<FileExportView> Export(DataFileWorkspace lab,string id,string category,string format,string[]? exclude)
{
    var view=lab.StartExport("self",id,category,format,exclude);
    var end=DateTime.UtcNow.AddSeconds(30);
    while(view.State=="Running"){if(DateTime.UtcNow>end)throw new TimeoutException("export did not finish");await Task.Delay(20);view=lab.GetExport("self",view.Id);}
    return view;
}
static async Task<DataFileView> Done(DataFileWorkspace lab,string id)
{
    var end=DateTime.UtcNow.AddSeconds(60);
    while(true){var view=lab.Get("self",id);if(view.State!="Running"){if(view.State!="Completed")throw new InvalidOperationException("simulation failed: "+view.State+" "+view.Error);return view;}if(DateTime.UtcNow>end)throw new TimeoutException("simulation did not finish");await Task.Delay(20);}
}
static void True(bool value,string message){if(!value)throw new InvalidOperationException(message);}
static void EqualNumber(long expected,long actual,string message){if(expected!=actual)throw new InvalidOperationException($"{message}: expected {expected} got {actual}");}
static void EqualText(string expected,string actual,string message){if(expected!=actual)throw new InvalidOperationException($"{message}: expected '{expected}' got '{actual}'");}
static void Throws(Action action,string contains,string message)
{
    try{action();}catch(InvalidOperationException error){if(!error.Message.Contains(contains,StringComparison.Ordinal))throw new InvalidOperationException($"{message}: unexpected text {error.Message}");return;}
    throw new InvalidOperationException(message+": no exception");
}
