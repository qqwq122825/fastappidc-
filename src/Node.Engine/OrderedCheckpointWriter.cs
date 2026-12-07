namespace Node.Engine;

// One physical writer, immutable snapshots, monotonically ordered acknowledgements.
// Coalescing may skip an intermediate checkpoint, never overwrite a newer one.
internal sealed class OrderedCheckpointWriter<T>(Action<T> write,Action<Exception> failed)
{
    private readonly object sync=new();
    private readonly List<(long Version,TaskCompletionSource Completion)> waiters=[];
    private (long Version,T Value)? pending;
    private long committed;
    private Task runner=Task.CompletedTask;
    private bool draining;
    public Task Submit(long version,T value)
    {
        lock(sync)
        {
            if(version<=committed)return Task.CompletedTask;
            if(waiters.Count>=4096)return Task.FromException(new IOException("检查点队列繁忙；未丢弃已接受的检查点。"));
            var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((version,done));
            if(pending is null||version>pending.Value.Version)pending=(version,value);
            if(!draining){draining=true;runner=Task.Run(Drain);}
            return done.Task;
        }
    }
    public Task WhenIdle(){lock(sync)return runner;}
    private async Task Drain()
    {
        while(true)
        {
            await Task.Delay(2).ConfigureAwait(false);
            (long Version,T Value) item;
            lock(sync){if(pending is null){draining=false;return;}item=pending.Value;pending=null;if(item.Version<=committed)continue;}
            Exception? error=null;
            try{write(item.Value);}catch(Exception e){error=e;try{failed(e);}catch{}}
            TaskCompletionSource[] done;
            lock(sync)
            {
                if(error is null)committed=Math.Max(committed,item.Version);
                done=waiters.Where(x=>x.Version<=item.Version).Select(x=>x.Completion).ToArray();
                waiters.RemoveAll(x=>x.Version<=item.Version);
            }
            foreach(var completion in done)if(error is null)completion.TrySetResult();else completion.TrySetException(error);
        }
    }
}
