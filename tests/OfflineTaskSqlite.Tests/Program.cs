using Microsoft.Data.Sqlite;
using Node.Contracts.Ui;
using OfflineTaskSqlite;

var root = Directory.CreateTempSubdirectory("desktop-rows-integration-");
var owner = Guid.NewGuid();
var task = Guid.NewGuid();
var file = Path.Combine(root.FullName, "results.sqlite");
try
{
    using var writer = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=file, Pooling=false }.ToString());
    writer.Open();
    void Exec(string sql) { using var cmd=writer.CreateCommand(); cmd.CommandText=sql; cmd.ExecuteNonQuery(); }
    Exec(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schema.sql")));
    Exec("""
        BEGIN IMMEDIATE;
        WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<305)
        INSERT INTO results(line,account,password,result,elapsed_ms,timeout_count,source_offset,source_length,device_used,device_limit,reason_code)
        SELECT i,CASE WHEN i IN (1,305) THEN 'demo001' ELSE 'demo1' END,'mock1',9,0,0,(i-1)*16,16,0,0,NULL FROM seq;
        INSERT INTO result_view_counts SELECT line,0,0 FROM results;
        UPDATE checkpoint SET through_line=301 WHERE singleton=1; COMMIT;
        """);
    var reader = new SqliteDesktopRows((o,t) =>
    {
        if(o!=owner || t!=task) throw new KeyNotFoundException();
        return new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=file, Mode=SqliteOpenMode.ReadOnly, Pooling=false }.ToString());
    });
    static void Check(bool ok) { if (!ok) throw new InvalidOperationException("Desktop SQLite query did not match the committed fixture."); }
    var last=await reader.ReadAsync(owner,task,ResultCategory.All,null);
    Check(last.Length==100 && last[0].Number==301 && last[^1].Number==202);
    var old=await reader.ReadAsync(owner,task,ResultCategory.Parsed,"demo001");
    Check(old.Length==1 && old[0].Number==1 && old[0].Account=="demo001" && old[0].Outcome=="解析成功未验证");
    Check((await reader.ReadAsync(owner,task,ResultCategory.Empty,"demo001")).Length==0);
    var duplicate=await reader.ReadAsync(owner,task,ResultCategory.Parsed,"demo1");
    Check(duplicate.Length==100 && duplicate[0].Number==301 && duplicate[^1].Number==202);
    try { await reader.ReadAsync(Guid.NewGuid(),task,ResultCategory.All,"demo1"); throw new Exception("foreign request succeeded"); }
    catch(KeyNotFoundException) { }
    using var cancelled=new CancellationTokenSource(); cancelled.Cancel();
    try { await reader.ReadAsync(owner,task,ResultCategory.All,"demo1",cancelled.Token); throw new Exception("cancel was ignored"); }
    catch(OperationCanceledException) { }
    Console.WriteLine("desktop_sqlite_reader=1 recent_max=100 exact_outside_cache=1 unconfirmed_hidden=1 owner_isolation=1");
}
finally { root.Delete(recursive:true); }
