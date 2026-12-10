using OfflineFixtures;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Node.Contracts;
using Node.Engine;
using Node.Engine.Verification;

internal static class BugfixRegressionTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Raw export starts at the first committed record, including a full-category selection",ExportStart);
        yield return ("History deletion removes exports from memory and after restart",DeleteExports);
        yield return ("Final timeout commits without requiring a replacement proxy",()=>FinalTimeout(false));
        yield return ("Final thrown stage timeout commits without requiring a replacement proxy",()=>FinalTimeout(true));
        yield return ("Expired sticky proxy is replaced before the next account starts",Ttl);
    }
    static string Root(){var root=Path.Combine(Path.GetTempPath(),"node-bugfix-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);return root;}
    static void Check(bool ok,string message){if(!ok)throw new Exception(message);}
    static async Task<DataFileView> Wait(DataFileWorkspace lab,string id)
    {
        var deadline=DateTime.UtcNow.AddSeconds(15);while(true){var view=lab.Get("self",id);if(view.State!="Running"){await Task.Delay(50);return lab.Get("self",id);}Check(DateTime.UtcNow<deadline,"task deadline");await Task.Delay(10);}
    }
    static async Task ExportStart()
    {
        var root=Root();var input=Path.Combine(root,"input.txt");await File.WriteAllTextAsync(input,"a----Fixture\r\nb----Fixture\nc----Fixture\r\nd----Fixture\ne----Fixture");
        using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"));var ready=lab.StartLocal("self",input,true);
        var done=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){Concurrency=1,StartRow=3,DelayMs=1,SuccessPercent=100}).Id);
        foreach(var category in new[]{"all","PasswordCorrect"}){using var output=new MemoryStream();await lab.ExportAsync("self",done.Id,category,output,default);var text=System.Text.Encoding.UTF8.GetString(output.ToArray());Check(text=="c----Fixture\r\nd----Fixture\ne----Fixture","export leaked skipped prefix: "+category);}
        Check(done.RowsCommitted==3,"selected rows");
    }
    static async Task<FileExportView> Export(DataFileWorkspace lab,string id)
    {
        var view=lab.StartExport("self",id,"all");while(view.State=="Running"){await Task.Delay(10);view=lab.GetExport("self",view.Id);}Check(view.State=="Completed","export completed");return view;
    }
    static async Task DeleteExports()
    {
        var root=Root();var input=Path.Combine(root,"input.txt");await File.WriteAllTextAsync(input,"fixture----OnlySynthetic");var data=Path.Combine(root,"data");
        string taskId,exportId,exportPath;
        using(var lab=OfflineWorkspace.Create(data)){var ready=lab.StartLocal("self",input,true);var done=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1}).Id);taskId=done.Id;var exported=await Export(lab,taskId);exportId=exported.Id;exportPath=lab.ExportDownloadPath("self",exportId);}
        using(var restarted=OfflineWorkspace.Create(data))
        {
            var loaded=restarted.Get("self",taskId);var loadedExport=restarted.GetExport("self",exportId);
            restarted.DeleteHistory("self",taskId);Check(!File.Exists(exportPath),"persisted export survived deletion");
            try{restarted.ExportDownloadPath("self",exportId);throw new Exception("deleted export remained downloadable");}catch(IOException){}
            Check(File.Exists(input),"original source preserved");
        }
    }
    static async Task FinalTimeout(bool thrown)
    {
        var root=Root();var input=Path.Combine(root,"input.txt");await File.WriteAllTextAsync(input,"fixture----OnlySynthetic");await using var socks=new Socks();
        var verifier=new FixtureVerifier(thrown);using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),accountVerifier:verifier);var ready=lab.StartLocal("self",input,true);
        var done=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){Concurrency=1,UseProxyFlow=true,DelayMs=1,ProxyRetryCount=0,ProxyTimeoutSeconds=1,DebugMode=true,DeferredTimeoutLimit=0},[new(){Address=socks.Address}]).Id);
        Check(done.State=="Completed"&&done.RowsCommitted==1&&done.Counts["Timeout"]==1,$"state={done.State} rows={done.RowsCommitted} timeout={done.Counts["Timeout"]}");
        Check(verifier.Calls==1&&socks.Greetings==1,"no replacement attempt after exhausted budget");
    }
    static async Task Ttl()
    {
        var root=Root();var input=Path.Combine(root,"input.txt");await File.WriteAllTextAsync(input,"first----Fixture\nsecond----Fixture\nthird----Fixture");await using var first=new Socks();await using var second=new Socks();
        var verifier=new TtlVerifier();using var lab=OfflineWorkspace.Create(Path.Combine(root,"data"),accountVerifier:verifier);var ready=lab.StartLocal("self",input,true);
        Task<IReadOnlyList<ProxyPoolNode>> Refill(int _,CancellationToken token)=>Task.FromResult<IReadOnlyList<ProxyPoolNode>>([new(){Address=second.Address}]);
        var done=await Wait(lab,lab.StartSimulation("self",ready.Id,new(){Concurrency=1,UseProxyFlow=true,DelayMs=1,ProxyTtlSeconds=1,ProxyTimeoutSeconds=2},[new(){Address=first.Address}],Refill).Id);
        Check(done.State=="Completed"&&done.RowsCommitted==3,"TTL task completes");var routes=verifier.Routes.ToArray();Check(routes.Length==3&&routes[0]==first.Address&&routes.Skip(1).All(x=>x==second.Address),"expired route reused for a new account");
    }
    sealed class FixtureVerifier(bool thrown):IAccountVerifier
    {
        public int Calls;
        public Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token){Interlocked.Increment(ref Calls);if(thrown)throw new RequestStageTimeoutException("fixture",TimeSpan.FromSeconds(1),new OperationCanceledException());return Task.FromResult(new AccountVerificationResult(AccountOutcome.Timeout,Evidence:new(null,"FIXTURE_TIMEOUT"),Retryable:true));}
    }
    sealed class TtlVerifier:IAccountVerifier
    {
        public ConcurrentQueue<string> Routes=[];
        public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token){Routes.Enqueue(request.ProxyAddress);if(Routes.Count==1)await Task.Delay(1400,token);return new(AccountOutcome.PasswordCorrect);}
    }
    sealed class Socks:IAsyncDisposable
    {
        readonly TcpListener listener=new(IPAddress.Loopback,0);readonly CancellationTokenSource stop=new();readonly Task loop;readonly ConcurrentBag<Task> clients=[];public string Address{get;}public int Greetings;
        public Socks(){listener.Start();Address="127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;loop=Accept();}
        async Task Accept(){try{while(true){var client=await listener.AcceptTcpClientAsync(stop.Token);clients.Add(Handle(client));}}catch(OperationCanceledException){}catch(ObjectDisposedException){}}
        async Task Handle(TcpClient client){try{using(client){var stream=client.GetStream();var bytes=new byte[3];await stream.ReadExactlyAsync(bytes,stop.Token);Interlocked.Increment(ref Greetings);await stream.WriteAsync(new byte[]{5,0},stop.Token);}}catch(OperationCanceledException){}}
        public async ValueTask DisposeAsync(){stop.Cancel();listener.Stop();await loop;await Task.WhenAll(clients);stop.Dispose();}
    }
}
