using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;

internal static class SoftwareErrorTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return("SQLite keeps account outcomes while recoverable failures do not create fatal errors.txt",async()=>
        {
            var root=Path.Combine(Path.GetTempPath(),"software-errors-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            try
            {
                foreach(var debug in new[]{false,true})
                {
                    var source=Path.Combine(root,"fixture.txt");await File.WriteAllLinesAsync(source,Enumerable.Range(1,5).Select(i=>$"fixture{i}@example.test----Synthetic-Pass-{i}"));
                    var data=Path.Combine(root,debug?"debug":"normal");string id;string folder;
                    using(var lab=new DataFileWorkspace(data,accountVerifier:new FixtureVerifier()))
                    {
                        var ready=lab.StartLocal("self",source,true);var job=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){Concurrency=2,ValidateRowFormat=false,DebugMode=debug,ProxyRetryCount=0,DeferredTimeoutLimit=0}).Id);id=job.Id;folder=Path.Combine(data,job.ResultDirectory);
                        Check(job.State=="Completed"&&job.RowsCommitted==5&&job.SqliteResultsVersion==1,"SQL completed");
                        var rows=lab.Page("self",id,"all",1,100).Rows;
                        Check(rows[0].Stage==1&&rows[0].Account=="fixture1@example.test"&&rows[0].Password=="Synthetic-Pass-1"&&rows[0].SoftwareError is null,"business stored, no software error");
                        Check(rows[1] is {Stage:0,HttpStatus:503,TimeoutCount:0,SoftwareError:null}&&rows[1].Reason.Contains("HTTP 503"),"normal 503 stays on the result and is not a fatal log");
                        Check(rows[2].SoftwareError is null&&rows[2].Reason.Length>0&&!rows[2].Reason.Contains("Synthetic-Pass-3"),"recoverable IO reason stays redacted on the result without a fatal log");
                        Check(rows[3].TimeoutCount==1&&rows[3].SoftwareError is null,"pure timeout count only");
                        Check(rows[4].Status=="Other"&&rows[4].AppleRawReason.Contains("真实苹果原因")&&!rows[4].AppleRawReason.Contains("fixture5@example.test")&&!rows[4].AppleRawReason.Contains("Synthetic-Pass-5"),"normal mode keeps sanitized Apple raw reason");
                        Check(!File.Exists(Path.Combine(folder,"errors.txt")),"recoverable HTTP/network/timeout outcomes create no fatal log");
                        Check(File.Exists(Path.Combine(folder,"attempts.jsonl"))==debug,"debug is additive only");
                        using var db=new SqliteConnection("Data Source="+Path.Combine(folder,"results.sqlite")+";Pooling=False");db.Open();using var command=db.CreateCommand();command.CommandText="SELECT password FROM results WHERE line=1";Check((string)command.ExecuteScalar()! =="Synthetic-Pass-1","password really in SQLite");
                        File.Delete(source);
                        Check(lab.Page("self",id,"all",1,100).Rows.Count==5,"read without original TXT");
                        var exported=await Export(lab,id,"details");var detail=await File.ReadAllTextAsync(lab.ExportDownloadPath("self",exported.Id));
                        Check(detail.Contains("fixture2@example.test\tSynthetic-Pass-2")&&detail.Contains("\tinit\t503\t")&&detail.Contains("\tcomplete\t")&&detail.Contains("苹果原始原因")&&detail.Contains("真实苹果原因"),"details export includes original business fields and Apple reason");
                        exported=await Export(lab,id,"accountPassword");var text=await File.ReadAllTextAsync(lab.ExportDownloadPath("self",exported.Id));Check(text.Contains("fixture1@example.test----Synthetic-Pass-1\r\n")&&!text.Contains("阶段"),"original account/password export shape");
                    }
                    // v30: a new process never reopens the task; the database stays for CLI export.
                    using(var reopened=new DataFileWorkspace(data))
                    {
                        var blocked=false;try{reopened.Page("self",id,"all",1,100);}catch(InvalidOperationException error){blocked=error.Message.Contains("任务不存在");}
                        Check(blocked,"restart does not reopen the task");
                        Check(TaskDatabaseInspector.List(data).Single(item=>item.Id==id).DatabaseRows==5,"database keeps every row for command-line export");
                    }
                }
            }
            finally{Directory.Delete(root,true);}
        });
        yield return("Unrecoverable program exception stops the task and writes one fatal errors.txt record",async()=>
        {
            var root=Path.Combine(Path.GetTempPath(),"fatal-errors-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
            try
            {
                var source=Path.Combine(root,"fixture.txt");await File.WriteAllLinesAsync(source,Enumerable.Range(1,3).Select(i=>$"fatal{i}@example.test----Secret-{i}"));
                var data=Path.Combine(root,"data");string folder;DataFileView job;
                using(var lab=new DataFileWorkspace(data,accountVerifier:new FatalVerifier()))
                {
                    var ready=lab.StartLocal("self",source,true);job=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){Concurrency=1,ValidateRowFormat=false,ProxyRetryCount=0}).Id);folder=Path.Combine(data,job.ResultDirectory);
                    Check(job.State=="Failed","fatal program exception stops the task: "+job.State);
                }
                var path=Path.Combine(folder,"errors.txt");Check(File.Exists(path),"fatal log created");var log=await File.ReadAllTextAsync(path);var lines=log.Split('\n',StringSplitOptions.RemoveEmptyEntries);
                Check(lines.Length==2&&lines[1].Split('\t').Length==16&&lines[1].Split('\t')[2]=="0"&&lines[1].Split('\t')[4].StartsWith("TaskFailure/")&&log.Contains("IndexOutOfRangeException")&&log.Contains("synthetic fatal bounds fault"),"one task-failure record plus header retains actual fatal type and cause");
                Check(!log.Contains("fatal2@example.test")&&!log.Contains("Secret-2"),"fatal log contains no account/password");
                Check(SoftwareDiagnostics.IsUnrecoverable(new IndexOutOfRangeException())&&!SoftwareDiagnostics.IsUnrecoverable(new IOException("recoverable")),"fatal classifier boundary");
            }
            finally{Directory.Delete(root,true);}
        });
        yield return("Software redaction handles known credentials, headers, URL/XML and 2048-character raw bound",()=>
        {
            var raw="password=abc Authorization: Bearer SecretToken Cookie=SecretCookie https://user:pwd@host/path?key=abc <key>spd</key><data>SECRET_DATA</data> fixture@example.test exact-pass";
            var safe=SoftwareDiagnostics.Redact(raw,2048,"exact-pass");Check(!safe.Contains("SecretCookie")&&!safe.Contains("SecretToken")&&!safe.Contains("exact-pass")&&!safe.Contains("SECRET_DATA")&&!safe.Contains("user:pwd")&&!safe.Contains("fixture@example.test"),"all sensitive forms removed: "+safe);
            Check(SoftwareDiagnostics.Redact(new string('测',3000)).Length==2048,"2048 chars");
            Check(typeof(DataFileWorkspace).Assembly.GetType("Node.Engine.Apple.AppleIdmsaVerifier") is null&&typeof(FileSimulationRequest).GetProperty("VerifyWeb") is null,"Web runtime and setting removed");return Task.CompletedTask;
        });
        yield return("SQLite timeout counter is not limited to the legacy 255-byte cache",()=>
        {
            var folder=Path.Combine(Path.GetTempPath(),"timeout-int-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
            try{var type=typeof(DataFileWorkspace).Assembly.GetType("Node.Engine.SqliteResultStore")!;using(var store=(IDisposable)Activator.CreateInstance(type,folder,"fixture",false)!){type.GetMethod("Append")!.Invoke(store,[1L,new AccountCredentials("a","p"),"PasswordCorrect",0L,4L,new VerificationEvidence(200){Stage=1},300,1,0,0,0,0,-1,0]);type.GetMethod("Flush")!.Invoke(store,[]);}using var db=new SqliteConnection("Data Source="+Path.Combine(folder,"results.sqlite")+";Pooling=False");db.Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT timeout_count FROM results";Check((long)cmd.ExecuteScalar()! ==300,"300 persisted exactly");}finally{Directory.Delete(folder,true);}return Task.CompletedTask;
        });
    }
    private static async Task<DataFileView> Wait(DataFileWorkspace lab,string id)
    {var end=DateTime.UtcNow.AddSeconds(15);while(true){var view=lab.Get("self",id);if(view.State!="Running")return view;Check(DateTime.UtcNow<end,"deadline");await Task.Delay(10);}}
    private static async Task<FileExportView> Export(DataFileWorkspace lab,string id,string format)
    {var job=lab.StartExport("self",id,"all",format);var end=DateTime.UtcNow.AddSeconds(15);while(job.State=="Running"){Check(DateTime.UtcNow<end,"export deadline");await Task.Delay(10);job=lab.GetExport("self",job.Id);}Check(job.State=="Completed",job.Error);return job;}
    private static void Check(bool condition,string message){if(!condition)throw new Exception(message);}
    private sealed class FixtureVerifier:IAccountVerifier
    {
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
        {
            var line=request.Record.LineNumber;
            if(line==1)return Task.FromResult(new AccountVerificationResult(AccountOutcome.PasswordCorrect,Evidence:new(200,"EC:0"){Stage=1,Ec=0,Hsc="0",Au=""}));
            if(line==2)return Task.FromResult(new AccountVerificationResult(AccountOutcome.Timeout,Evidence:new(503,"NET_SERVER",Reason:"HTTP 503 synthetic software error"){Stage=0}));
            if(line==3){var error=new IOException("Synthetic-Pass-3 token=SecretToken cookie=SecretCookie "+string.Concat(Enumerable.Repeat(@"C:\fixture\reason\",400)),new Win32Exception(5,"access denied"));return Task.FromResult(new AccountVerificationResult(AccountOutcome.Other,Evidence:SoftwareDiagnostics.FromException(error,1)));}
            if(line==5)return Task.FromResult(new AccountVerificationResult(AccountOutcome.Other,Evidence:new VerificationEvidence(200,"EC:-22421",Reason:"归纳原因"){Stage=0,SoftwareError=new(){Category="Protocol",ErrorType="EC:-22421",Reason="归纳原因",RawError="真实苹果原因 fixture5@example.test Synthetic-Pass-5"}}));
            return Task.FromResult(new AccountVerificationResult(AccountOutcome.Timeout,Evidence:SoftwareDiagnostics.FromException(new TimeoutException(),0)));
        }
    }
    private sealed class FatalVerifier:IAccountVerifier
    {
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
            =>request.Record.LineNumber==2?Task.FromException<AccountVerificationResult>(new IndexOutOfRangeException("synthetic fatal bounds fault")):Task.FromResult(new AccountVerificationResult(AccountOutcome.PasswordCorrect,Evidence:new(200,"EC:0")));
    }
}
