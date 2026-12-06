using Microsoft.Data.Sqlite;
using Node.Engine.Verification;

namespace Node.Engine.Apple;

/// <summary>Durable lifetime metadata only. Identity material stays in the compatible
/// per-device format. Hot state is cached; one short-lived writer groups up to 256
/// reservations per FULL-synchronous WAL commit. Normal per-account use is RAM-only
/// inside an 8-use reservation; returning an unused device checkpoints exact usage.</summary>
internal sealed class DeviceLifetimeStore
{
    private readonly string path;
    private readonly object sync=new();
    private readonly Dictionary<string,Handle> cache=new(StringComparer.Ordinal);
    private readonly Queue<Write> writes=[];
    private bool draining;
    private long committedWrites,committedTransactions;
    public (long Writes,long Transactions) Metrics=>(Interlocked.Read(ref committedWrites),Interlocked.Read(ref committedTransactions));
    public DeviceLifetimeStore(string path)
    {
        this.path=path;
        using var db=Open();using var command=db.CreateCommand();
        command.CommandText="""
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS device_lifetimes(
              device_id TEXT PRIMARY KEY,slot TEXT NOT NULL,used INTEGER NOT NULL DEFAULT 0,reserved_through INTEGER NOT NULL DEFAULT 0,
              use_limit INTEGER NOT NULL DEFAULT 0,pending_delete INTEGER NOT NULL DEFAULT 0,
              deleted INTEGER NOT NULL DEFAULT 0);
            """;command.ExecuteNonQuery();
        command.CommandText="SELECT count(*) FROM pragma_table_info('device_lifetimes') WHERE name='reserved_through'";
        if((long)command.ExecuteScalar()! == 0)
        {command.CommandText="ALTER TABLE device_lifetimes ADD COLUMN reserved_through INTEGER NOT NULL DEFAULT 0";command.ExecuteNonQuery();}
        command.CommandText="SELECT device_id,slot,MAX(used,reserved_through),use_limit,pending_delete,deleted FROM device_lifetimes WHERE deleted=0";
        using var reader=command.ExecuteReader();
        while(reader.Read())
        {
            var used=reader.GetInt32(2);var limit=reader.GetInt32(3);var deleted=reader.GetInt32(5)!=0;
            cache[reader.GetString(0)]=new(this,reader.GetString(0),reader.GetString(1),used,reader.GetInt32(4)!=0||(!deleted&&limit>0&&used>=limit),deleted);
        }
    }
    private SqliteConnection Open()
    {
        var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Pooling=false}.ToString());
        try{db.Open();using var cmd=db.CreateCommand();cmd.CommandText="PRAGMA busy_timeout=5000; PRAGMA synchronous=FULL;";cmd.ExecuteNonQuery();return db;}
        catch{db.Dispose();throw;}
    }
    public Handle[] Pending(){lock(sync)return cache.Values.Where(h=>h.PendingDelete&&!h.Deleted).ToArray();}
    public bool IsUnused(string id)
    {lock(sync)return cache.TryGetValue(id,out var handle)&&handle.Used==0&&!handle.PendingDelete&&!handle.Deleted;}
    public async Task<Handle> ForAsync(string slot,string id,CancellationToken token)
    {
        lock(sync)if(cache.TryGetValue(id,out var old))
        {
            if(old.PendingDelete||old.Deleted)throw new InvalidOperationException("Device identity is retired.");return old;
        }
        // Existing JSON identities import once with zero KNOWN uses: old releases
        // never stored a recoverable lifetime count. All subsequent uses are durable.
        await Enqueue((db,tx)=>
        {
            using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="INSERT OR IGNORE INTO device_lifetimes(device_id,slot) VALUES($id,$slot)";
            cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$slot",slot);cmd.ExecuteNonQuery();return 0;
        },token);
        lock(sync)
        {
            if(cache.TryGetValue(id,out var old))return old;
            var handle=new Handle(this,id,slot,0,false,false);cache.Add(id,handle);return handle;
        }
    }
    private Task<int> Enqueue(Func<SqliteConnection,SqliteTransaction,int> action,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();var item=new Write(action);
        lock(sync){writes.Enqueue(item);if(!draining){draining=true;_ = Task.Run(DrainAsync);}}
        // Once accepted, do not cancel the acknowledgement: otherwise a committed
        // reservation could be lost from RAM and reused. The batch is bounded/async.
        return item.Completion.Task;
    }
    private async Task DrainAsync()
    {
        while(true)
        {
            await Task.Delay(2).ConfigureAwait(false);List<Write> batch=[];
            lock(sync)
            {
                while(batch.Count<256&&writes.TryDequeue(out var item))batch.Add(item);
                if(batch.Count==0){draining=false;return;}
            }
            var results=new int[batch.Count];Exception? failure=null;
            try
            {
                using var db=Open();using var tx=db.BeginTransaction();
                for(var i=0;i<batch.Count;i++)results[i]=batch[i].Action(db,tx);
                tx.Commit();Interlocked.Add(ref committedWrites,batch.Count);Interlocked.Increment(ref committedTransactions);
            }
            catch(Exception error){failure=error;}
            // Connections close BEFORE waking callers, including tests/cleanup.
            for(var i=0;i<batch.Count;i++)
                if(failure is not null)batch[i].Completion.TrySetException(failure);else batch[i].Completion.TrySetResult(results[i]);
            lock(sync)if(writes.Count==0){draining=false;return;}
        }
    }
    private sealed class Write(Func<SqliteConnection,SqliteTransaction,int> action)
    {
        public readonly Func<SqliteConnection,SqliteTransaction,int> Action=action;
        public readonly TaskCompletionSource<int> Completion=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    internal sealed class Handle(DeviceLifetimeStore owner,string id,string slot,int used,bool pending,bool deleted):IDeviceLifetime
    {
        private int usedCount=used,reservedThrough=used,pendingDelete=pending?1:0,isDeleted=deleted?1:0;
        private readonly SemaphoreSlim gate=new(1,1);
        public const int ReservationSize=8;
        public string Slot{get;}=slot;
        public int Used=>Volatile.Read(ref usedCount);
        public bool PendingDelete=>Volatile.Read(ref pendingDelete)!=0;
        public bool Deleted=>Volatile.Read(ref isDeleted)!=0;
        public async ValueTask<int> ConsumeAsync(int limit,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if(PendingDelete||Deleted)throw new InvalidOperationException("Device identity is retired.");
                if(Used>=limit)throw new InvalidOperationException("Device lifetime exhausted.");
                if(Used<Volatile.Read(ref reservedThrough))return Interlocked.Increment(ref usedCount);
                var before=Used;
                var value=await owner.Enqueue((db,tx)=>
            {
                using var cmd=db.CreateCommand();cmd.Transaction=tx;
                cmd.CommandText="UPDATE device_lifetimes SET reserved_through=MIN($limit,MAX(used,reserved_through)+$block),use_limit=$limit WHERE device_id=$id AND pending_delete=0 AND deleted=0 AND MAX(used,reserved_through)<$limit RETURNING reserved_through";
                cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$limit",limit);cmd.Parameters.AddWithValue("$block",ReservationSize);
                return cmd.ExecuteScalar() is long count?checked((int)count):-1;
            },token).ConfigureAwait(false);
                if(value<0)throw new InvalidOperationException("Device lifetime exhausted or retired.");
                Volatile.Write(ref reservedThrough,value);
                // A crash recovers at the reserved upper bound (never overuses).
                // A normal return checkpoints exact usage and gives unused credits back.
                Volatile.Write(ref usedCount,before+1);return before+1;
            }
            finally{gate.Release();}
        }
        public async ValueTask CheckpointAsync(CancellationToken token)
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if(PendingDelete||Deleted)return;
                var actual=Used;
                await owner.Enqueue((db,tx)=>
                {
                    using var cmd=db.CreateCommand();cmd.Transaction=tx;
                    cmd.CommandText="UPDATE device_lifetimes SET used=$used,reserved_through=$used WHERE device_id=$id AND pending_delete=0 AND deleted=0";
                    cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$used",actual);return cmd.ExecuteNonQuery();
                },token).ConfigureAwait(false);
                Volatile.Write(ref reservedThrough,actual);
            }
            finally{gate.Release();}
        }
        public async ValueTask MarkRetiredAsync(CancellationToken token)
        {
            Volatile.Write(ref pendingDelete,1);
            await owner.Enqueue((db,tx)=>
            {
                using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="UPDATE device_lifetimes SET pending_delete=1 WHERE device_id=$id";cmd.Parameters.AddWithValue("$id",id);return cmd.ExecuteNonQuery();
            },token).ConfigureAwait(false);
        }
        public async Task MarkDeletedAsync(CancellationToken token)
        {
            await owner.Enqueue((db,tx)=>
            {
                using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="UPDATE device_lifetimes SET pending_delete=1,deleted=1 WHERE device_id=$id";cmd.Parameters.AddWithValue("$id",id);return cmd.ExecuteNonQuery();
            },token).ConfigureAwait(false);
            Volatile.Write(ref isDeleted,1);
            lock(owner.sync)owner.cache.Remove(id);
        }
    }
}
