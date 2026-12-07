using Microsoft.Data.Sqlite;
using Node.Contracts;
using System.Text.Json;

namespace Node.Engine;

/// <summary>Small task catalogue plus proxy IDs; account rows stay in streamed files.</summary>
internal sealed partial class TaskHistoryStore
{
    private readonly object sync=new();
    private readonly string connectionString;
    public string Path { get; }
    public TaskHistoryStore(string path)
    {
        Path=System.IO.Path.GetFullPath(path);Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        connectionString=new SqliteConnectionStringBuilder{DataSource=Path,Mode=SqliteOpenMode.ReadWriteCreate,Pooling=false,DefaultTimeout=10}.ToString();
        using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="""
        PRAGMA journal_mode=WAL;
        CREATE TABLE IF NOT EXISTS tasks(
          owner TEXT NOT NULL,id TEXT NOT NULL,name TEXT NOT NULL,source_path TEXT NOT NULL,
          created_utc TEXT NOT NULL,updated_utc TEXT NOT NULL,state TEXT NOT NULL,view_json TEXT NOT NULL,
          PRIMARY KEY(owner,id));
        CREATE INDEX IF NOT EXISTS tasks_by_time ON tasks(owner,updated_utc DESC,id);
        CREATE TABLE IF NOT EXISTS proxy_entries(
          id INTEGER PRIMARY KEY AUTOINCREMENT,owner TEXT NOT NULL,task_id TEXT NOT NULL,address TEXT NOT NULL,
          UNIQUE(owner,task_id,address));
        CREATE TABLE IF NOT EXISTS device_entries(
          id INTEGER PRIMARY KEY AUTOINCREMENT,owner TEXT NOT NULL,task_id TEXT NOT NULL,device_id TEXT NOT NULL,
          created_utc TEXT NOT NULL,used INTEGER NOT NULL,max_uses INTEGER NOT NULL,model TEXT NOT NULL DEFAULT '',os_version TEXT NOT NULL DEFAULT '',
          UNIQUE(owner,task_id,device_id));
        PRAGMA user_version=2;
        """;cmd.ExecuteNonQuery();
        foreach(var (name,sql) in new[]{("model","ALTER TABLE device_entries ADD COLUMN model TEXT NOT NULL DEFAULT ''"),("os_version","ALTER TABLE device_entries ADD COLUMN os_version TEXT NOT NULL DEFAULT ''")})
        {
            cmd.Parameters.Clear();cmd.CommandText="SELECT count(*) FROM pragma_table_info('device_entries') WHERE name=$name";cmd.Parameters.AddWithValue("$name",name);
            if(Convert.ToInt32(cmd.ExecuteScalar())==0){cmd.Parameters.Clear();cmd.CommandText=sql;cmd.ExecuteNonQuery();}
        }
    }
    private SqliteConnection Open(){var db=new SqliteConnection(connectionString);db.Open();return db;}
    public string ResultDirectory(string owner,string id)
    {
        lock(sync){using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="SELECT view_json FROM tasks WHERE owner=$owner AND id=$id";cmd.Parameters.AddWithValue("$owner",owner);cmd.Parameters.AddWithValue("$id",id);return cmd.ExecuteScalar() is string json?JsonSerializer.Deserialize<DataFileView>(json)?.ResultDirectory??"":"";}
    }
    public DataFileView? ReadView(string owner,string id)
    {
        lock(sync)
        {
            using var db=Open();using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT view_json FROM tasks WHERE owner=$owner AND id=$id";
            cmd.Parameters.AddWithValue("$owner",owner);cmd.Parameters.AddWithValue("$id",id);
            return cmd.ExecuteScalar() is string json?JsonSerializer.Deserialize<DataFileView>(json):null;
        }
    }
    public void Clear()
    {
        lock(sync)
        {
            using var db=Open();using var cmd=db.CreateCommand();
            cmd.CommandText="BEGIN IMMEDIATE; DELETE FROM proxy_entries; DELETE FROM device_entries; DELETE FROM tasks; DELETE FROM sqlite_sequence WHERE name IN ('proxy_entries','device_entries'); COMMIT;";
            cmd.ExecuteNonQuery();cmd.CommandText="PRAGMA wal_checkpoint(TRUNCATE);";cmd.ExecuteNonQuery();
            cmd.CommandText="VACUUM;";cmd.ExecuteNonQuery();
        }
    }
    public void Upsert(string owner,DataFileView view,string sourcePath,DateTimeOffset? created=null,bool onlyIfMissing=false)
    {
        lock(sync){using var db=Open();using var cmd=db.CreateCommand();cmd.CommandText="""
        INSERT INTO tasks(owner,id,name,source_path,created_utc,updated_utc,state,view_json)
        VALUES($owner,$id,$name,$path,$created,$updated,$state,$json)
        ON CONFLICT(owner,id) DO UPDATE SET name=excluded.name,source_path=excluded.source_path,
        updated_utc=excluded.updated_utc,state=excluded.state,view_json=excluded.view_json;
        """;if(onlyIfMissing)cmd.CommandText=cmd.CommandText[..cmd.CommandText.IndexOf("ON CONFLICT",StringComparison.Ordinal)]+"ON CONFLICT(owner,id) DO NOTHING;";cmd.Parameters.AddWithValue("$owner",owner);cmd.Parameters.AddWithValue("$id",view.Id);cmd.Parameters.AddWithValue("$name",view.Name);cmd.Parameters.AddWithValue("$path",sourcePath);
        cmd.Parameters.AddWithValue("$created",(created??DateTimeOffset.UtcNow).ToString("O"));cmd.Parameters.AddWithValue("$updated",DateTimeOffset.UtcNow.ToString("O"));cmd.Parameters.AddWithValue("$state",view.State);cmd.Parameters.AddWithValue("$json",JsonSerializer.Serialize(view));cmd.ExecuteNonQuery();}
    }
    public TaskHistoryPage List(string owner,int offset,int limit,bool resultsOnly=false)
    {
        if(offset<0||limit is <1 or >100)throw new ArgumentException();
        lock(sync){using var db=Open();using var count=db.CreateCommand();count.CommandText="SELECT count(*) FROM tasks WHERE owner=$owner";count.Parameters.AddWithValue("$owner",owner);var total=(long)count.ExecuteScalar()!;
        using var cmd=db.CreateCommand();cmd.CommandText="SELECT id,created_utc,updated_utc,source_path,view_json FROM tasks WHERE owner=$owner ORDER BY updated_utc DESC,id DESC LIMIT $limit OFFSET $offset";cmd.Parameters.AddWithValue("$owner",owner);cmd.Parameters.AddWithValue("$limit",limit);cmd.Parameters.AddWithValue("$offset",offset);
        if(resultsOnly){const string clause=" AND CASE WHEN json_valid(view_json) THEN coalesce(json_extract(view_json,'$.ValidationStarted'),0) ELSE 1 END=1";count.CommandText+=clause;total=(long)count.ExecuteScalar()!;cmd.CommandText=cmd.CommandText.Replace(" ORDER BY",clause+" ORDER BY");}
        using var reader=cmd.ExecuteReader();var items=new List<TaskHistoryItem>();while(reader.Read()){DataFileView view;
            try{view=JsonSerializer.Deserialize<DataFileView>(reader.GetString(4))??throw new JsonException("Missing history view.");}
            catch(JsonException error){view=new(){Id=reader.GetString(0),Name="历史记录损坏",State="Failed",Error="历史记录不可用／冲突："+error.Message};}
            items.Add(new(){Id=reader.GetString(0),Name=view.Name,CreatedUtc=reader.GetString(1),UpdatedUtc=reader.GetString(2),State=view.State,RowsCommitted=view.RowsCommitted,TotalBytes=view.TotalBytes,DebugMode=view.DebugMode,SourceAvailable=File.Exists(reader.GetString(3)),SourcePath=reader.GetString(3),View=view});}return new(){Total=total,Offset=offset,Limit=limit,Items=items};}
    }
    public void Delete(string owner,string id)
    {
        lock(sync){using var db=Open();using var tx=db.BeginTransaction();using var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText="DELETE FROM proxy_entries WHERE owner=$owner AND task_id=$id; DELETE FROM device_entries WHERE owner=$owner AND task_id=$id; DELETE FROM tasks WHERE owner=$owner AND id=$id;";cmd.Parameters.AddWithValue("$owner",owner);cmd.Parameters.AddWithValue("$id",id);cmd.ExecuteNonQuery();tx.Commit();}
    }
    public int[] RegisterProxies(string owner,string taskId,IReadOnlyList<ProxyPoolNode> nodes)
    {
        lock(sync){using var db=Open();using var transaction=db.BeginTransaction();var result=new int[nodes.Count];
        using var insert=db.CreateCommand();insert.Transaction=transaction;insert.CommandText="INSERT OR IGNORE INTO proxy_entries(owner,task_id,address) VALUES($owner,$task,$address)";
        insert.Parameters.AddWithValue("$owner",owner);insert.Parameters.AddWithValue("$task",taskId);var address=insert.Parameters.AddWithValue("$address","");
        using var select=db.CreateCommand();select.Transaction=transaction;select.CommandText="SELECT id FROM proxy_entries WHERE owner=$owner AND task_id=$task AND address=$address";select.Parameters.AddWithValue("$owner",owner);select.Parameters.AddWithValue("$task",taskId);var selected=select.Parameters.AddWithValue("$address","");
        insert.Prepare();select.Prepare();
        for(var i=0;i<nodes.Count;i++){address.Value=selected.Value=nodes[i].Address;insert.ExecuteNonQuery();result[i]=checked((int)(long)select.ExecuteScalar()!);}transaction.Commit();return result;}
    }
    public Dictionary<int,string> ProxyAddresses(string owner,string taskId,IEnumerable<int> ids)
    {
        var wanted=ids.Where(id=>id>0).Distinct().ToArray();if(wanted.Length==0)return [];if(wanted.Length>500)throw new ArgumentException();
        lock(sync){using var db=Open();using var cmd=db.CreateCommand();cmd.Parameters.AddWithValue("$owner",owner);cmd.Parameters.AddWithValue("$task",taskId);var names=wanted.Select((id,i)=>{var name="$id"+i;cmd.Parameters.AddWithValue(name,id);return name;});cmd.CommandText="SELECT id,address FROM proxy_entries WHERE owner=$owner AND task_id=$task AND id IN ("+string.Join(',',names)+")";using var reader=cmd.ExecuteReader();var result=new Dictionary<int,string>();while(reader.Read())result.Add(reader.GetInt32(0),reader.GetString(1));return result;}
    }
}
