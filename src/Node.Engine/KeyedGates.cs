namespace Node.Engine;
public sealed class KeyedMonitor
{
    private sealed class Entry {internal readonly object Sync=new();internal int Users;}
    private readonly object sync=new();private readonly Dictionary<string,Entry> entries=new(StringComparer.Ordinal);
    internal int Count {get{lock(sync)return entries.Count;}}
    public IDisposable Enter(string key)
    {
        Entry entry;lock(sync){if(!entries.TryGetValue(key,out entry!))entries[key]=entry=new();entry.Users++;}
        try{Monitor.Enter(entry.Sync);return new Lease(this,key,entry);}catch{Remove(key,entry);throw;}
    }
    private void Remove(string key,Entry entry){lock(sync)if(--entry.Users==0)entries.Remove(key);}
    private sealed class Lease(KeyedMonitor owner,string key,Entry entry):IDisposable
    {
        private int disposed;public void Dispose(){if(Interlocked.Exchange(ref disposed,1)!=0)return;Monitor.Exit(entry.Sync);owner.Remove(key,entry);}
    }
}
internal sealed class KeyedAsyncGate
{
    private sealed class Entry {internal readonly SemaphoreSlim Gate=new(1,1);internal int Users;}
    private readonly object sync=new();private readonly Dictionary<string,Entry> entries=new(StringComparer.Ordinal);
    internal int Count {get{lock(sync)return entries.Count;}}
    internal async ValueTask<IDisposable> EnterAsync(string key,CancellationToken token)
    {
        Entry entry;lock(sync){if(!entries.TryGetValue(key,out entry!))entries[key]=entry=new();entry.Users++;}
        try{await entry.Gate.WaitAsync(token).ConfigureAwait(false);return new Lease(this,key,entry);}catch{Remove(key,entry);throw;}
    }
    private void Remove(string key,Entry entry)
    {
        var dispose=false;lock(sync)if(--entry.Users==0){entries.Remove(key);dispose=true;}
        if(dispose)entry.Gate.Dispose();
    }
    private sealed class Lease(KeyedAsyncGate owner,string key,Entry entry):IDisposable
    {
        private int disposed;public void Dispose(){if(Interlocked.Exchange(ref disposed,1)!=0)return;entry.Gate.Release();owner.Remove(key,entry);}
    }
}
