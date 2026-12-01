using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;

internal static class ResumeTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Stop saves exact committed offset; resume appends101-style range without rechecking prefix",async()=>
        {
            var dir=Folder();var file=Path.Combine(dir,"1000.txt");await File.WriteAllLinesAsync(file,Enumerable.Range(1,1000).Select(i=>$"fixture{i}----MockOnly"));var verifier=new Recorder();using var lab=new DataFileWorkspace(Path.Combine(dir,"data"),accountVerifier:verifier);var ready=lab.StartLocal("self",file,true);var job=lab.StartSimulation("self",ready.Id,new(){SkipAfterAccountSuccess=true,Concurrency=10,DelayMs=10});await Until(()=>lab.Get("self",job.Id).RowsCommitted>=100);lab.Cancel("self",job.Id);var stopped=await Wait(lab,job.Id);Check(stopped.State=="Cancelled"&&stopped.RowsCommitted>0&&stopped.RowsCommitted<1000,"saved partial prefix");var path=Path.Combine(dir,"data",stopped.ResultDirectory,"rows.bin");var prefix=Prefix(path,stopped.RowsCommitted*32);var oldOffset=stopped.BytesRead;var oldCalls=verifier.Lines.ToArray();await lab.ResumeSimulationAsync("self",job.Id);var done=await Wait(lab,job.Id);Check(done.State=="Completed"&&done.Id==job.Id&&done.RowsCommitted==1000&&done.ResumeCount==1&&done.ResumeStartRow==stopped.RowsCommitted+1&&done.ResumeStartByte==oldOffset,"same task resumes exact next row/byte");Check(Prefix(path,stopped.RowsCommitted*32).SequenceEqual(prefix),"original result prefix not rewritten");Check(verifier.Lines.Where(n=>n<=stopped.RowsCommitted).Count()==oldCalls.Count(n=>n<=stopped.RowsCommitted),"no verification of committed rows");Check(done.Sha256==""&&done.ChecksumScope=="NotRecomputedAfterResume","no hidden full-source hash pass");
        });
        yield return ("Resume restores successful-account skip scope and rejects changed source/completed task",async()=>
        {
            var dir=Folder();var file=Path.Combine(dir,"input.txt");await File.WriteAllLinesAsync(file,Enumerable.Range(1,500).Select(i=>i==1?"known----MockOnly":$"fixture{i}----MockOnly"));var verifier=new Recorder{FirstCorrect=true};var root=Path.Combine(dir,"data");string id;long rows;
            using(var lab=new DataFileWorkspace(root,accountVerifier:verifier)){var ready=lab.StartLocal("self",file,true);var live=lab.StartSimulation("self",ready.Id,new(){SkipAfterAccountSuccess=true,Concurrency=2,DelayMs=10});id=live.Id;await Until(()=>lab.Get("self",id).RowsCommitted>=10);lab.Cancel("self",id);var stopped=await Wait(lab,id);rows=stopped.RowsCommitted;}
            await Task.Delay(30);using var reopened=new DataFileWorkspace(root,accountVerifier:verifier);await reopened.ResumeSimulationAsync("self",id);var done=await Wait(reopened,id);Check(done.RowsCommitted==500&&done.AccountsSucceeded==1&&verifier.Lines.Count(n=>n==1)==1,"committed success is not rechecked after reopening");try{await reopened.ResumeSimulationAsync("self",id);throw new Exception("completed resume accepted");}catch(InvalidOperationException){}
            var another=reopened.StartLocal("self",file,true);var partial=reopened.StartSimulation("self",another.Id,new(){Concurrency=1,DelayMs=10});await Until(()=>reopened.Get("self",partial.Id).RowsCommitted>=10);reopened.Cancel("self",partial.Id);await Wait(reopened,partial.Id);await File.AppendAllTextAsync(file,"changed----MockOnly\n");try{await reopened.ResumeSimulationAsync("self",partial.Id);throw new Exception("changed source accepted");}catch(InvalidDataException){}
        });
        yield return ("100 concurrent requests with missing row37 resume at earliest saved gap, never101",async()=>
        {
            var dir=Folder();var file=Path.Combine(dir,"gaps1000.txt");await File.WriteAllLinesAsync(file,Enumerable.Range(1,1000).Select(i=>$"fixture{i}----MockOnly"));var verifier=new HoleVerifier();using var lab=new DataFileWorkspace(Path.Combine(dir,"data"),accountVerifier:verifier);var ready=lab.StartLocal("self",file,true);var live=lab.StartSimulation("self",ready.Id,new(){Concurrency=100,DelayMs=1});await Until(()=>verifier.FastDone>=100&&verifier.SlowEntered);await Task.Delay(50);lab.Cancel("self",live.Id);var stopped=await Wait(lab,live.Id);Check(stopped.RowsCommitted>0&&stopped.RowsCommitted<37,"earliest unresolved gap is not skipped despite later completed rows");var offset=stopped.BytesRead;await lab.ResumeSimulationAsync("self",live.Id);var done=await Wait(lab,live.Id);Check(done.RowsCommitted==1000&&done.State=="Completed"&&done.ResumeStartRow==stopped.RowsCommitted+1&&done.ResumeStartByte==offset&&verifier.SlowCalls==2,"missing request is retried; completed prefix preserved");Console.WriteLine($"RESUME_HOLE_100 savedPrefix={stopped.RowsCommitted} resumeRow={done.ResumeStartRow} missingRow37Retried=true finalRows=1000");
        });
        yield return ("64-bit checkpoint seeks beyond2GiB directly without reading huge sparse prefix",async()=>
        {
            var dir=Folder();var file=Path.Combine(dir,"sparse.txt");await File.WriteAllTextAsync(file,"fixture----MockOnly\n");var root=Path.Combine(dir,"data");string id,folder;
            using(var lab=new DataFileWorkspace(root)){var ready=lab.StartLocal("self",file,true);var live=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1});var done=await Wait(lab,live.Id);id=live.Id;folder=Path.Combine(root,done.ResultDirectory);}
            await Task.Delay(30);var offset=2L*1024*1024*1024+1;using(var output=new FileStream(file,FileMode.Open,FileAccess.Write)){output.SetLength(offset);output.Position=offset-1;output.WriteByte(10);output.Write("tail----MockOnly\n"u8);}
            var record=new byte[32];BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(8),offset-1);BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(16),offset);record[24]=11;record[25]=5;await File.WriteAllBytesAsync(Path.Combine(folder,"rows.bin"),record);foreach(var category in DataFileWorkspace.Categories)await File.WriteAllBytesAsync(Path.Combine(folder,category+".idx"),category=="Other"?new byte[8]:Array.Empty<byte>());
            var manifest=Path.Combine(folder,"job.json");var saved=JsonNode.Parse(await File.ReadAllTextAsync(manifest))!;var view=saved["view"]!;view["state"]="Cancelled";view["rowsCommitted"]=1;view["rowsRead"]=1;view["bytesRead"]=offset;view["totalBytes"]=new FileInfo(file).Length;view["totalRows"]=0;foreach(var category in DataFileWorkspace.Categories)view["counts"]![category]=category=="Other"?1:0;saved["modifiedTicks"]=new FileInfo(file).LastWriteTimeUtc.Ticks;await File.WriteAllTextAsync(manifest,saved.ToJsonString());
            using var resumed=new DataFileWorkspace(root);var clock=System.Diagnostics.Stopwatch.StartNew();await resumed.ResumeSimulationAsync("self",id);var final=await Wait(resumed,id);Check(final.State=="Completed"&&final.RowsCommitted==2&&final.ResumeStartByte==offset&&final.ResumeStartRow==2&&clock.Elapsed.TotalSeconds<5,"long offset seek, no scan of2GiB prefix");Console.WriteLine($"RESUME_2GIB_FIXTURE offset={offset} rows=2 elapsedMs={clock.ElapsedMilliseconds} sparsePrefixNotScanned=true");
        });
    }
    private static string Folder(){var p=Path.Combine(Path.GetTempPath(),"task-resume-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(p);return p;}
    private static void Check(bool value,string message){if(!value)throw new InvalidOperationException(message);}
    private static async Task Until(Func<bool> condition){var end=DateTime.UtcNow.AddSeconds(20);while(!condition()){Check(DateTime.UtcNow<end,"fixture deadline");await Task.Delay(10);}}
    private static async Task<DataFileView> Wait(DataFileWorkspace lab,string id){DataFileView result=null!;await Until(()=>{result=lab.Get("self",id);return result.State!="Running";});return result;}
    private static byte[] Prefix(string path,long length){using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);var b=new byte[checked((int)length)];file.ReadExactly(b);return SHA256.HashData(b);}
    private sealed class HoleVerifier:IAccountVerifier
    {
        public int FastDone,SlowCalls;public volatile bool SlowEntered;
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken token){if(r.Record.LineNumber==37&&Interlocked.Increment(ref SlowCalls)==1){SlowEntered=true;await Task.Delay(10000,token);}await Task.Delay(1,token);Interlocked.Increment(ref FastDone);return new(AccountOutcome.PasswordIncorrect);}
    }
    private sealed class Recorder:IAccountVerifier
    {
        public readonly ConcurrentBag<long> Lines=[];public bool FirstCorrect;
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest r,CancellationToken token){Lines.Add(r.Record.LineNumber);await Task.Delay(r.DelayMs,token);return new(FirstCorrect&&r.Record.LineNumber==1?AccountOutcome.PasswordCorrect:AccountOutcome.PasswordIncorrect);}
    }
}
