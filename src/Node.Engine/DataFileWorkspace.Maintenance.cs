using Node.Contracts;
using Node.Engine.Verification;
namespace Node.Engine;
public sealed partial class DataFileWorkspace
{
    private static void AwaitClosed(IEnumerable<Task> runners)
    {
        try{Task.WhenAll(runners).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();}
        catch(TimeoutException error){throw new InvalidOperationException("后台写入尚未关闭，未执行删除/清理；请稍后重试。",error);}
        catch(Exception error)when(error is not (OutOfMemoryException or AccessViolationException)){}
    }
    // Operator maintenance: stop everything, then drop this process's run
    // directories and in-memory task state. External source TXT and proxy
    // settings are never touched. No database and no task catalogue remain.
    public object ClearData()
    {
        if(!scanGate.Wait(0))throw new InvalidOperationException("请先停止文件任务。");
        if(!exportGate.Wait(0)){scanGate.Release();throw new InvalidOperationException("请先停止导出。");}
        try
        {
            Job[] closing;DevicePool[] pools;
            lock(sync){closing=jobs.Values.ToArray();pools=devicePools.Values.ToArray();}
            AwaitClosed(closing.Where(job=>job.Runner is not null).Select(job=>job.Runner!));
            AwaitClosed([DrainCheckpoints(closing)]);
            lock(maintenanceSync)
            {
                if(!string.Equals(Path.GetFullPath(root),Path.Combine(dataRoot,"file-cache"),StringComparison.OrdinalIgnoreCase))throw new IOException("缓存目录不匹配。");
                if(!string.Equals(tasksRoot,Path.Combine(dataRoot,"tasks"),StringComparison.OrdinalIgnoreCase))throw new IOException("任务目录不匹配。");
                void CheckTree(string path)
                {
                    if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("缓存包含链接，未清理。");
                    foreach(var entry in Directory.EnumerateFileSystemEntries(path))
                    {if((File.GetAttributes(entry)&FileAttributes.ReparsePoint)!=0)throw new IOException("缓存包含链接，未清理。");if(Directory.Exists(entry))CheckTree(entry);}
                }
                CheckTree(root);CheckTree(tasksRoot);
                var suffix=".clear-"+Guid.NewGuid().ToString("N");var retired=root+suffix;var retiredTasks=tasksRoot+suffix;
                Directory.Move(root,retired);try{Directory.Move(tasksRoot,retiredTasks);}catch{Directory.Move(retired,root);throw;}
                Directory.CreateDirectory(root);Directory.CreateDirectory(tasksRoot);
                try{foreach(var pool in pools)pool.ClearIdleAsync().GetAwaiter().GetResult();}
                catch{Directory.Delete(root);Directory.Delete(tasksRoot);Directory.Move(retired,root);Directory.Move(retiredTasks,tasksRoot);throw;}
                foreach(var job in closing)job.Cancellation?.Dispose();
                lock(sync){foreach(var export in exports.Values)export.Cancel.Dispose();jobs.Clear();exports.Clear();folders.Clear();uploadLocks.Clear();lastTaskKey=null;catalogue.Clear();}
                Directory.Delete(retired,true);Directory.Delete(retiredTasks,true);
                return new{cleared=true,cacheEntries=0,historyTasks=0,proxyEntries=0,preserved="外部原始TXT与代理设置"};
            }
        }
        finally{exportGate.Release();scanGate.Release();}
    }
    // Debug attempts are read straight from the CURRENT task folder; nothing is
    // recovered from an earlier process.
    public DebugTracePage DebugTrace(string owner,string id,int offset=0,int limit=100)
    {
        if(offset<0||limit is <1 or >500)throw new ArgumentException();var job=Find(owner,id);var view=Get(owner,id);var items=new List<ProxyAttemptTrace>();
        if(!view.DebugMode||offset>=view.DebugAttemptsWritten)return new(view.DebugAttemptsWritten,offset,limit,items);
        using var index=new FileStream(Path.Combine(job.Folder,"attempts.idx"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite);using var data=new FileStream(Path.Combine(job.Folder,"attempts.jsonl"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        index.Position=offset*8L;var bytes=new byte[8];
        for(long i=offset;i<view.DebugAttemptsWritten&&items.Count<limit;i++)
        {
            index.ReadExactly(bytes);data.Position=System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(bytes);var line=new byte[4096];var count=0;var ended=false;
            while(count<line.Length){var value=data.ReadByte();if(value<0)break;if(value==10){ended=true;break;}line[count++]=(byte)value;}
            if(!ended||count==0)throw new InvalidDataException("Invalid trace boundary.");items.Add(System.Text.Json.JsonSerializer.Deserialize<ProxyAttemptTrace>(line.AsSpan(0,count),new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!);
        }
        return new(view.DebugAttemptsWritten,offset,limit,items);
    }
    // Starting a new task discards every finished task's in-memory state, so the
    // backend never accumulates progress, proxies or devices from earlier runs.
    private void ForgetFinishedTasks(string owner,string keep,string? preflight)
    {
        Job[] stale;
        lock(sync)stale=jobs.Where(item=>item.Key.StartsWith(owner+":",StringComparison.Ordinal))
            .Where(item=>item.Value.View.Id!=keep&&item.Value.View.Id!=preflight)
            .Where(item=>item.Value.Runner is null||item.Value.Runner.IsCompleted||(!item.Value.Finalizing&&item.Value.View.State!="Running"))
            .Select(item=>item.Value).ToArray();
        foreach(var job in stale)
        {
            lock(sync){jobs.Remove(owner+":"+job.View.Id);folders.Remove(owner+":"+job.View.Id);}
            catalogue.Forget(owner,job.View.Id);
            try{job.Cancellation?.Dispose();job.StopRequested?.Dispose();}catch(ObjectDisposedException){}
        }
    }
}
