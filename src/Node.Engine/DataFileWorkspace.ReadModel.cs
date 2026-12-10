using System.Diagnostics;
using Node.Contracts;
namespace Node.Engine;
public sealed partial class DataFileWorkspace
{
    // Display-only FIFO snapshots: up to 14 filters x 100 committed rows for ONE
    // selected task. Completion retains them; selecting another task/clear/dispose
    // releases the previous task. Searches and normal pagination are not cached.
    private sealed record CommittedPreviewEntry(long Prefix,long Start,long Version,long Total,DataFileRow[] Rows);
    public DataFilePage PageCommitted(string owner,string id,string category,long page,int size,string query="",bool recentPreview=false)
    {
        Category(category);query=NormalizePreviewQuery(query);
        if(page<1||size is <1 or >500)throw new ArgumentException("Invalid page.");
        var clock=Stopwatch.StartNew();var job=Find(owner,id);DataFileView view;long? count;
        CommittedPreviewEntry? cached=null;bool cacheable;
        lock(sync)
        {
            view=job.View;
            var committed=job.DurableCounts??(view.State!="Running"?view.Counts:null);
            count=category=="all"?view.RowsCommitted:committed?.GetValueOrDefault(category);
            cacheable=!IsStopping&&recentPreview&&page==1&&size==100&&query.Length==0&&view.SqliteResultsVersion>0;
            if(cacheable)
            {
                if(!ReferenceEquals(previewJob,job))
                {
                    previewJob?.CommittedPreview.Clear();previewJob=job;
                }
                job.CommittedPreview.TryGetValue(category,out cached);
            }
        }
        if(view.SqliteResultsVersion==0)
        {
            if(query.Length>0)throw new InvalidOperationException("旧二进制历史没有邮箱索引；请导出后查询。");
            return Page(owner,id,category,page,size);
        }
        long total;
        if(view.RowsCommitted==0)total=0;
        else if(query.Length>0)total=SqliteResultStore.CountFiltered(job.Folder,category,Math.Max(1,view.StartRow)-1,CommittedLastLine(view),query);
        else if(count is {} durable)total=durable;
        else {Interlocked.Increment(ref job.CommittedCountFallbacks);total=SqliteResultStore.CountCategory(job.Folder,category,Math.Max(1,view.StartRow)-1,CommittedLastLine(view));}
        var skip=checked((page-1)*size);var recent=recentPreview&&page==1&&query.Length==0;
        var reusable=cacheable&&cached is not null&&cached.Start==view.StartRow&&cached.Version==view.PreviewContentVersion&&cached.Prefix<=view.RowsCommitted&&cached.Total<=total;
        DataFileRow[] rows;
        if(reusable&&cached!.Total==total)
        {
            rows=cached.Rows;Interlocked.Increment(ref job.PreviewCacheHits);
        }
        else if(reusable&&cached!.Prefix<view.RowsCommitted)
        {
            // SQL fetches only the newly committed suffix. Append it at the tail,
            // retain the most recent100, and drop oldest references immediately.
            var after=checked(Math.Max(1,cached.Start)-1+cached.Prefix);
            Interlocked.Increment(ref job.PreviewReadCount);
            var added=SqliteResultStore.ReadRecent(job.Folder,category,after,CommittedLastLine(view),100);
            added.Reverse();Interlocked.Add(ref job.PreviewRowsLoaded,added.Count);
            rows=cached.Rows.Concat(added).TakeLast(100).ToArray();
        }
        else
        {
            if(skip>=total)rows=[];
            else
            {
                Interlocked.Increment(ref job.PreviewReadCount);
                var loaded=recent?SqliteResultStore.ReadRecent(job.Folder,category,Math.Max(1,view.StartRow)-1,CommittedLastLine(view),(int)Math.Min(size,total))
                    :SqliteResultStore.Read(job.Folder,category,skip,(int)Math.Min(size,total-skip),Math.Max(1,view.StartRow)-1,CommittedLastLine(view),query);
                if(recent)loaded.Reverse();Interlocked.Add(ref job.PreviewRowsLoaded,loaded.Count);rows=loaded.ToArray();
            }
        }
        if(cacheable)
        {
            var entry=new CommittedPreviewEntry(view.RowsCommitted,view.StartRow,view.PreviewContentVersion,total,rows);
            lock(sync)
                if(!IsStopping&&ReferenceEquals(previewJob,job)&&job.View.PreviewContentVersion==view.PreviewContentVersion&&
                    (!job.CommittedPreview.TryGetValue(category,out var newer)||newer.Version!=view.PreviewContentVersion||newer.Prefix<=view.RowsCommitted))
                    job.CommittedPreview[category]=entry;
        }
        return new(){Total=total,Page=page,PageSize=size,Rows=[..rows],Query=query,Preview=recentPreview&&page==1,HasMore=recentPreview?total>rows.Length:total>skip+rows.Length,QueryMs=clock.Elapsed.TotalMilliseconds};
    }
}
