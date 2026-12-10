using Node.Engine.Verification;
using Node.Contracts;
namespace Node.Engine;
public sealed partial class DataFileWorkspace
{
    // Administrator-only endpoint owns the request gate; scan/export gates also
    // exclude background writers. Never delete arbitrary source paths/settings.
    public object ClearData()
    {
        if(!scanGate.Wait(0))throw new InvalidOperationException("请先停止文件任务。");
        if(!exportGate.Wait(0)){scanGate.Release();throw new InvalidOperationException("请先停止导出。");}
        try
        {
            Task[] finishing;Job[] closing;DevicePool[] pools;
            lock(sync)
            {
                if(jobs.Values.Any(job=>job.View.Mode=="PreflightOnly_NoBusinessValidation"&&job.Runner is { IsCompleted:false }))throw new InvalidOperationException("文件总数仍在后台分片读取，请稍后清理。");
                closing=jobs.Values.ToArray();pools=devicePools.Values.ToArray();finishing=closing.Where(job=>job.Runner is not null).Select(job=>job.Runner!).Concat(exportRunners.Values).ToArray();
            }
            AwaitClosed(finishing);AwaitClosed([DrainCheckpoints(closing)]);
            lock(maintenanceSync)
            {
                var expected=Path.GetFullPath(Path.Combine(dataRoot,"file-cache"));
                if(!string.Equals(Path.GetFullPath(root),expected,StringComparison.OrdinalIgnoreCase))throw new IOException("缓存目录不匹配。");
                void CheckTree(string path)
                {
                    if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("缓存包含链接，未清理。");
                    foreach(var entry in Directory.EnumerateFileSystemEntries(path))
                    {if((File.GetAttributes(entry)&FileAttributes.ReparsePoint)!=0)throw new IOException("缓存包含链接，未清理。");if(Directory.Exists(entry))CheckTree(entry);}
                }
                if(!string.Equals(tasksRoot,Path.Combine(dataRoot,"tasks"),StringComparison.OrdinalIgnoreCase))throw new IOException("任务目录不匹配。");
                CheckTree(root);CheckTree(tasksRoot);
                var suffix=".clear-"+Guid.NewGuid().ToString("N");var retired=root+suffix;var retiredTasks=tasksRoot+suffix;
                Directory.Move(root,retired);try{Directory.Move(tasksRoot,retiredTasks);}catch{Directory.Move(retired,root);throw;}
                Directory.CreateDirectory(root);Directory.CreateDirectory(tasksRoot);
                try{foreach(var pool in pools)pool.ClearIdleAsync().GetAwaiter().GetResult();history.Clear();}
                catch{Directory.Delete(root);Directory.Delete(tasksRoot);Directory.Move(retired,root);Directory.Move(retiredTasks,tasksRoot);throw;}
                foreach(var job in closing)job.Cancellation?.Dispose();
                lock(sync){foreach(var export in exports.Values)export.Cancel.Dispose();previewJob?.CommittedPreview.Clear();previewJob=null;jobs.Clear();exports.Clear();exportRunners.Clear();historyImported.Clear();uploadLocks.Clear();}
                Directory.Delete(retired,true);Directory.Delete(retiredTasks,true);
                return new{cleared=true,cacheEntries=0,historyTasks=0,proxyEntries=0,preserved="外部原始TXT与代理设置"};
            }
        }
        finally{exportGate.Release();scanGate.Release();}
    }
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
    public TaskHistoryPage History(string owner,int offset=0,int limit=50,bool resultsOnly=false)
    {
        lock(maintenanceSync)
        {
            bool import;lock(sync)import=!historyImported.Contains(owner);
            if(import)
            {
                foreach(var file in (Directory.Exists(OwnerRoot(owner))?Directory.EnumerateFiles(OwnerRoot(owner),"job.json",SearchOption.AllDirectories):Enumerable.Empty<string>()).Concat(Directory.EnumerateFiles(tasksRoot,"job.json",SearchOption.AllDirectories)))
                {
                    try{var saved=Load<Persisted>(file);if(file.StartsWith(tasksRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&saved.Owner!=owner)continue;
                    // Import only missing catalogue entries. Reconcile each displayed
                    // task below, so a bad task cannot abort the whole list.
                    history.Upsert(owner,saved.View,saved.SourcePath,File.GetCreationTimeUtc(file),true);}catch(Exception e)when(e is IOException or InvalidDataException or System.Text.Json.JsonException or ArgumentException){}
                }
                lock(sync)historyImported.Add(owner);
            }
            var page=history.List(owner,offset,limit,resultsOnly);
            return page with{Items=page.Items.Select(item=>
            {
                try
                {
                    var visible=Get(owner,item.Id);
                    return item with{State=visible.State,RowsCommitted=visible.RowsCommitted,View=visible};
                }
                catch(Exception error)when(error is IOException or InvalidDataException or System.Text.Json.JsonException or ArgumentException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                {
                    // Read-only projection: never persist this synthetic failure over
                    // either original terminal record or manufacture missing metadata.
                    return item with{State="Failed",View=item.View with{State="Failed",Error="历史记录不可用／冲突："+error.Message}};
                }
            }).ToList()};
        }
    }
    public DataFileView SelectHistory(string owner,string id)
    {
        lock(maintenanceSync)
        {
            var job=Find(owner,id);lock(sync)if(IsBusy)throw new InvalidOperationException("任务运行中不能切换历史。");
            Store(Path.Combine(OwnerRoot(owner),"current.json"),id);Save(job);return Get(owner,id);
        }
    }
    private static void AwaitClosed(IEnumerable<Task> runners)
    {
        try{Task.WhenAll(runners).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();}
        catch(TimeoutException error){throw new InvalidOperationException("后台写入尚未关闭，未执行删除/清理；请稍后重试。",error);}
    }
    public object DeleteHistory(string owner,string id)
    {
        var terminal=Find(owner,id);Task? finishing;
        lock(sync){if(terminal.View.State=="Running"||terminal.Finalizing)throw new InvalidOperationException("运行中的任务不能删除；请先终止。");finishing=terminal.Runner;}
        if(finishing is not null)AwaitClosed([finishing]);AwaitClosed([DrainCheckpoints([terminal])]);
        lock(maintenanceSync)
        {
            var job=Find(owner,id);
            bool busy;lock(sync)busy=!job.View.ValidationStarted||job.View.State=="Running"||job.Finalizing||exports.Values.Any(x=>x.View.FileId==id&&x.View.State=="Running");
            if(busy)throw new InvalidOperationException("运行/暂停/导出中的任务不能删除；请先终止。");
            var folder=Path.GetFullPath(job.Folder);
            if(!folder.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)&&!folder.StartsWith(tasksRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new IOException("目录不匹配。");
            if((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0)throw new IOException("任务目录为链接，未删除。");
            // Discover persisted exports too: a restart empties the in-memory dictionary.
            var exportRoot=Path.Combine(OwnerRoot(owner),"exports");var related=new List<(string Id,string Folder)>();
            if(Directory.Exists(exportRoot))
            {
                if((File.GetAttributes(exportRoot)&FileAttributes.ReparsePoint)!=0)throw new IOException("导出目录为链接，未删除。");
                foreach(var path in Directory.EnumerateDirectories(exportRoot))
                {
                    var exportId=Path.GetFileName(path);if(!Guid.TryParseExact(exportId,"N",out _))continue;
                    if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("导出目录为链接，未删除。");
                    var manifest=Path.Combine(path,"export.json");
                    if(File.Exists(manifest)&&Load<FileExportView>(manifest).FileId==id)related.Add((exportId,path));
                }
            }
            var moved=new List<(string Original,string Retired)>();var suffix=".delete-"+Guid.NewGuid().ToString("N");
            try
            {
                foreach(var path in related.Select(item=>item.Folder).Prepend(folder))
                {var retired=path+suffix;Directory.Move(path,retired);moved.Add((path,retired));}
                history.Delete(owner,id);
            }
            catch{foreach(var item in moved.AsEnumerable().Reverse())Directory.Move(item.Retired,item.Original);throw;}
            lock(sync)
            {
                foreach(var export in exports.Where(item=>item.Key.StartsWith(owner+":",StringComparison.Ordinal)&&item.Value.View.FileId==id).ToArray())
                {export.Value.Cancel.Dispose();exports.Remove(export.Key);}jobs.Remove(owner+":"+id);if(ReferenceEquals(previewJob,job)){job.CommittedPreview.Clear();previewJob=null;}
            }
            var pointer=Path.Combine(OwnerRoot(owner),"current.json");if(File.Exists(pointer)&&Load<string>(pointer)==id)File.Delete(pointer);
            foreach(var item in moved)Directory.Delete(item.Retired,true);
            return new{deleted=true,id,originalSourcePreserved=true};
        }
    }
}
