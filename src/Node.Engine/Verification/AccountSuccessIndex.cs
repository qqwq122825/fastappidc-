using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace Node.Engine.Verification;

public readonly record struct AccountKey(ulong A,ulong B,ulong C,ulong D)
{
    internal byte[] Bytes(){var b=new byte[32];BinaryPrimitives.WriteUInt64LittleEndian(b,A);BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8),B);BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(16),C);BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(24),D);return b;}
    internal static AccountKey From(ReadOnlySpan<byte> b)=>new(BinaryPrimitives.ReadUInt64LittleEndian(b),BinaryPrimitives.ReadUInt64LittleEndian(b[8..]),BinaryPrimitives.ReadUInt64LittleEndian(b[16..]),BinaryPrimitives.ReadUInt64LittleEndian(b[24..]));
}

/// <summary>Task-local success-only lookup, NOT a per-account verification mutex.
/// Fixed8MiB Bloom negative filter, bounded LRU/pending writes, batched SQLite persistence.
/// Bloom positives are ALWAYS confirmed; account/password bytes are never persisted here.</summary>
public sealed class AccountSuccessIndex : IAsyncDisposable
{
    private const int PendingCapacity=4096,BloomMask=(1<<26)-1;
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private readonly object stateSync=new(),dbSync=new();private readonly ulong[] bloom=new ulong[1<<20];
    private readonly Dictionary<AccountKey,(long Line,LinkedListNode<AccountKey> Node)> cache=[];
    private readonly LinkedList<AccountKey> lru=new();private readonly Dictionary<AccountKey,long> pending=[];
    private readonly int cacheCapacity;private readonly SemaphoreSlim credits=new(PendingCapacity,PendingCapacity);
    private readonly Channel<(AccountKey Key,long Line)> writes=Channel.CreateBounded<(AccountKey,long)>(new BoundedChannelOptions(PendingCapacity){SingleReader=true,FullMode=BoundedChannelFullMode.Wait});
    private readonly CancellationTokenSource failed=new();private Exception? failure;private readonly Task writer;
    private readonly SqliteConnection db;private readonly SqliteCommand lookup,insert;private readonly SqliteParameter lookupKey,insertKey,insertLine;
    private long succeeded,written,writeTicks;private int pendingPeak,disposed,completing;
    public long WrittenAccounts=>Interlocked.Read(ref written);
    public double WriteMilliseconds=>Interlocked.Read(ref writeTicks)*1000d/System.Diagnostics.Stopwatch.Frequency;
    public int PendingPeak=>Volatile.Read(ref pendingPeak);
    public long SucceededAccounts=>Interlocked.Read(ref succeeded);
    public int CachedAccounts {get{lock(stateSync)return cache.Count;}}
    public int PendingAccounts {get{lock(stateSync)return pending.Count;}}
    public AccountSuccessIndex(string path,int cacheCapacity=4096,long? committedRows=null)
    {
        if(cacheCapacity is <1 or >65536)throw new ArgumentOutOfRangeException(nameof(cacheCapacity));this.cacheCapacity=cacheCapacity;
        db=new(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString());db.Open();
        using(var cmd=db.CreateCommand()){cmd.CommandText="PRAGMA journal_mode=WAL;PRAGMA synchronous=NORMAL;PRAGMA locking_mode=EXCLUSIVE;PRAGMA wal_autocheckpoint=16384;PRAGMA journal_size_limit=67108864;PRAGMA cache_size=-16384;PRAGMA cache_spill=OFF;CREATE TABLE IF NOT EXISTS succeeded(account_key BLOB PRIMARY KEY,success_line INTEGER NOT NULL) WITHOUT ROWID;";cmd.ExecuteNonQuery();}
        lookup=db.CreateCommand();lookup.CommandText="SELECT success_line FROM succeeded WHERE account_key=$key";lookupKey=lookup.Parameters.Add("$key",SqliteType.Blob);lookup.Prepare();
        insert=db.CreateCommand();insert.CommandText="INSERT INTO succeeded(account_key,success_line) VALUES($key,$line) ON CONFLICT(account_key) DO UPDATE SET success_line=min(succeeded.success_line,excluded.success_line)";insertKey=insert.Parameters.Add("$key",SqliteType.Blob);insertLine=insert.Parameters.Add("$line",SqliteType.Integer);insert.Prepare();
        if(committedRows is { } prefix){using var prune=db.CreateCommand();prune.CommandText="DELETE FROM succeeded WHERE success_line>$prefix";prune.Parameters.AddWithValue("$prefix",prefix);prune.ExecuteNonQuery();}
        using(var cmd=db.CreateCommand()){cmd.CommandText="SELECT account_key FROM succeeded";using var reader=cmd.ExecuteReader();while(reader.Read()){BloomAdd(AccountKey.From((byte[])reader[0]));succeeded++;}}
        writer=Task.Run(WriteAsync);
    }
    public static AccountKey? Key(ReadOnlySpan<byte> line,bool firstLine)
    {
        if(firstLine&&line.StartsWith("\uFEFF"u8))line=line[3..];
        if(!AccountPasswordFormat.TrySplit(line,out var separator,out _))return null;
        try{StrictUtf8.GetCharCount(line[..separator]);}catch(DecoderFallbackException){return null;}
        Span<byte> hash=stackalloc byte[32];SHA256.HashData(line[..separator],hash);return AccountKey.From(hash);
    }
    private bool MayContain(AccountKey key){for(ulong i=0;i<6;i++){var bit=(int)((key.A+i*(key.B|1))&BloomMask);if((Volatile.Read(ref bloom[bit>>6])&(1UL<<(bit&63)))==0)return false;}return true;}
    private void BloomAdd(AccountKey key){for(ulong i=0;i<6;i++){var bit=(int)((key.A+i*(key.B|1))&BloomMask);Volatile.Write(ref bloom[bit>>6],bloom[bit>>6]|(1UL<<(bit&63)));}}
    private void Cache(AccountKey key,long line)
    {
        LinkedListNode<AccountKey> node;
        if(cache.Remove(key,out var old)){node=old.Node;lru.Remove(node);}
        else if(cache.Count>=cacheCapacity){node=lru.Last!;cache.Remove(node.Value);lru.RemoveLast();}
        else node=new(key);
        node.Value=key;lru.AddFirst(node);cache.Add(key,(line,node));
    }
    private long MemoryLine(AccountKey key)
    {
        if(cache.TryGetValue(key,out var hit)){if(lru.First!=hit.Node){lru.Remove(hit.Node);lru.AddFirst(hit.Node);}return hit.Line;}
        return pending.GetValueOrDefault(key);
    }
    private void CheckFailure(){if(Volatile.Read(ref failure) is { } error)throw new IOException("成功账号索引写入失败。",error);}
    private long DiskLine(AccountKey key){lock(dbSync){lookupKey.Value=key.Bytes();return lookup.ExecuteScalar() is long value?value:0;}}
    public long FindSuccess(AccountKey key)
    {
        CheckFailure();if(!MayContain(key))return 0;
        lock(stateSync){var known=MemoryLine(key);if(known>0)return known;}
        var stored=DiskLine(key);lock(stateSync){if(stored>0){Cache(key,stored);return stored;}return MemoryLine(key);}
    }
    public async ValueTask MarkSucceededAsync(AccountKey key,long line,CancellationToken token)
    {
        if(line<1)throw new ArgumentOutOfRangeException(nameof(line));token.ThrowIfCancellationRequested();var existing=FindSuccess(key);if(existing>0&&existing<=line)return;
        if(!credits.Wait(0))
        {
            using var stop=CancellationTokenSource.CreateLinkedTokenSource(token,failed.Token);
            try{await credits.WaitAsync(stop.Token);}catch(OperationCanceledException){CheckFailure();throw;}
        }
        var queued=false;
        try
        {
            void QueueKnown(long known)
            {
                CheckFailure();if(known>0&&known<=line){Cache(key,known);return;}
                if(!writes.Writer.TryWrite((key,line)))throw new IOException("成功账号索引已停止。");
                pending[key]=line;pendingPeak=Math.Max(pendingPeak,pending.Count);if(known==0){BloomAdd(key);Interlocked.Increment(ref succeeded);}Cache(key,line);queued=true;
            }
            bool disk;
            lock(stateSync){var known=MemoryLine(key);disk=known==0&&MayContain(key);if(!disk)QueueKnown(known);}
            if(disk)
            {
                // Hold dbSync through the second memory check so a committed+evicted
                // account cannot disappear between the disk lookup and admission.
                lock(dbSync){var stored=DiskLine(key);lock(stateSync){var known=MemoryLine(key);QueueKnown(known>0?known:stored);}}
            }
        }
        finally{if(!queued)credits.Release();}
    }
    private async Task WriteAsync()
    {
        var batch=new List<(AccountKey Key,long Line)>(1024);
        try
        {
            while(await writes.Reader.WaitToReadAsync())
            {
                batch.Clear();if(writes.Reader.TryRead(out var first))batch.Add(first);
                if(Volatile.Read(ref completing)==0&&writes.Reader.Count<256)await Task.Delay(25);while(batch.Count<1024&&writes.Reader.TryRead(out var next))batch.Add(next);
                var started=System.Diagnostics.Stopwatch.GetTimestamp();
                lock(dbSync)
                {
                    using var tx=db.BeginTransaction();insert.Transaction=tx;
                    foreach(var item in batch){insertKey.Value=item.Key.Bytes();insertLine.Value=item.Line;insert.ExecuteNonQuery();}tx.Commit();insert.Transaction=null;
                }
                Interlocked.Add(ref writeTicks,System.Diagnostics.Stopwatch.GetTimestamp()-started);Interlocked.Add(ref written,batch.Count);
                lock(stateSync){foreach(var item in batch)if(pending.GetValueOrDefault(item.Key)==item.Line)pending.Remove(item.Key);}credits.Release(batch.Count);
            }
        }
        catch(Exception error){Volatile.Write(ref failure,error);failed.Cancel();writes.Writer.TryComplete(error);throw;}
    }
    public long RebuildFromRow(long committedRows){lock(stateSync)return pending.Count==0?committedRows+1:Math.Min(committedRows+1,pending.Values.Min());}
    public async Task CompleteAsync(){Interlocked.Exchange(ref completing,1);writes.Writer.TryComplete();await writer;}
    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        try{await CompleteAsync();}finally{lookup.Dispose();insert.Dispose();db.Dispose();credits.Dispose();failed.Dispose();}
    }
}
