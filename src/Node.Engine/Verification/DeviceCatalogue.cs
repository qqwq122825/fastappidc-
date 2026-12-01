using System.Threading.Channels;
namespace Node.Engine.Verification;

internal sealed record DeviceCatalogueChange(RegisteredDevice? Device,int Used,int Limit,int Id,TaskCompletionSource<int>? Completion);

/// <summary>Bounded async bridge. Registration never blocks worker threads on
/// one SQLite transaction per device; usage updates are NOT per-account writes.</summary>
internal sealed class DeviceCatalogue
{
    private readonly Channel<DeviceCatalogueChange> queue;
    private readonly Task writer;
    public DeviceCatalogue(TaskHistoryStore history,string owner,string taskId,int capacity)
    {
        queue=Channel.CreateBounded<DeviceCatalogueChange>(new BoundedChannelOptions(capacity){SingleReader=true,FullMode=BoundedChannelFullMode.Wait});
        writer=WriteAsync(history,owner,taskId);
    }
    public async Task<int> RegisterAsync(RegisteredDevice device,int used,int limit,CancellationToken token)
    {
        var completion=new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await queue.Writer.WriteAsync(new(device,used,limit,0,completion),token);return await completion.Task.WaitAsync(token);
    }
    public ValueTask UpdateAsync(int id,int used)=>queue.Writer.WriteAsync(new(null,used,0,id,null));
    public async Task CompleteAsync(){queue.Writer.TryComplete();await writer;}
    private async Task WriteAsync(TaskHistoryStore history,string owner,string taskId)
    {
        var batch=new List<DeviceCatalogueChange>(256);
        try
        {
            while(await queue.Reader.WaitToReadAsync())
            {
                batch.Clear();if(!queue.Reader.TryRead(out var first))continue;batch.Add(first);
                await Task.Delay(10);while(batch.Count<1024&&queue.Reader.TryRead(out var next))batch.Add(next);
                var ids=history.ApplyDeviceChanges(owner,taskId,batch);
                for(var i=0;i<batch.Count;i++)batch[i].Completion?.TrySetResult(ids[i]);
            }
        }
        catch(Exception error)
        {
            queue.Writer.TryComplete(error);foreach(var item in batch)item.Completion?.TrySetException(error);while(queue.Reader.TryRead(out var item))item.Completion?.TrySetException(error);throw;
        }
    }
}
