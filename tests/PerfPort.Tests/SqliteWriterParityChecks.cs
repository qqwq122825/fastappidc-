using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Node.Engine;
using Node.Engine.Verification;
internal static class SqliteWriterParityChecks
{
    private delegate void AppendRow(long line,AccountCredentials? credentials,string result,long offset,long length,VerificationEvidence? evidence,int timeouts,int elapsed,int srp,int used,int limit,int reason,int proxy,int device);
    private const string ModeVariable="DATAVERIFIER_SQLITE_APPEND_MODE";
    internal static void Run()
    {
        var type=typeof(DataFileWorkspace).Assembly.GetType("Node.Engine.SqliteResultStore")!;
        var folder=Path.Combine(Path.GetTempPath(),"writer-parity-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        var prior=Environment.GetEnvironmentVariable(ModeVariable);
        try
        {
            foreach(var debug in new[]{false,true})
            {
                string? reference=null;
                foreach(var mode in new[]{"managed","native"})
                {
                    var dir=Path.Combine(folder,debug+"-"+mode);Directory.CreateDirectory(dir);Environment.SetEnvironmentVariable(ModeVariable,mode);
                    var store=Activator.CreateInstance(type,BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance,null,[dir,"synthetic",debug],null)!;
                    var append=type.GetMethod("Append")!.CreateDelegate<AppendRow>(store);var flush=type.GetMethod("Flush")!.CreateDelegate<Action>(store);
                    for(var i=1;i<=257;i++)
                    {
                        var e=new VerificationEvidence(i%5==0?null:200+i%5,"SIM_"+i,"未执行","合成原因'\n\t","合成超时",true){Stage=i%3==0?null:i%2,Ec=i%7==0?null:-(long)i,Hsc=i%4==0?null:"HSC'中文",Au=i%6==0?null:"AU-"+i};
                        append(i,i%11==0?null:new($"fixture{i}@example.invalid","synthetic-'中文"),i%3==0?"Timeout":i%3==1?"PasswordCorrect":"Other",i*51L,50,e,i%4,i*10,0,i%29,29,i%20,i%200,i%17);
                    }
                    flush();
                    try{append(1,new("duplicate@example.invalid","synthetic"),"Other",0,1,new(),0,0,0,0,1,0,0,0);throw new Exception("Duplicate primary key accepted");}catch(SqliteException error)when(error.SqliteErrorCode==19){}
                    ((IDisposable)store).Dispose();
                    using var db=new SqliteConnection($"Data Source={Path.Combine(dir,"results.sqlite")};Mode=ReadOnly;Pooling=False");db.Open();
                    using var query=db.CreateCommand();query.CommandText="SELECT * FROM results ORDER BY line";
                    using var reader=query.ExecuteReader();var rows=new List<object?[]>();
                    while(reader.Read()){var row=new object?[reader.FieldCount];for(var c=0;c<row.Length;c++)row[c]=reader.IsDBNull(c)?null:reader.GetValue(c);rows.Add(row);}
                    if(rows.Count!=257)throw new Exception("Writer lost records in "+mode+" mode");
                    if(rows.Any(row=>row.Length!=25))throw new Exception("Result column count changed");
                    var actual=JsonSerializer.Serialize(rows);
                    if(reference is null)reference=actual;else if(reference!=actual)throw new Exception("Managed/native persistence differs across columns or nulls");
                }
            }
            // Dispose without Flush must leave uncommitted rows unacknowledged.
            foreach(var mode in new[]{"managed","native"})
            {
                Environment.SetEnvironmentVariable(ModeVariable,mode);
                var dir=Path.Combine(folder,"rollback-"+mode);Directory.CreateDirectory(dir);
                var store=Activator.CreateInstance(type,BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance,null,[dir,"synthetic",false],null)!;
                type.GetMethod("Append")!.CreateDelegate<AppendRow>(store)(1,new("fixture@example.invalid","synthetic"),"Other",0,1,new(),0,0,0,0,1,0,0,0);((IDisposable)store).Dispose();
                using var db=new SqliteConnection($"Data Source={Path.Combine(dir,"results.sqlite")};Mode=ReadOnly;Pooling=False");db.Open();
                using var query=db.CreateCommand();query.CommandText="SELECT count(*) FROM results";
                if((long)query.ExecuteScalar()! !=0)throw new Exception("Unflushed transaction unexpectedly persisted in "+mode+" mode");
            }
        }
        finally{Environment.SetEnvironmentVariable(ModeVariable,prior);Directory.Delete(folder,true);}
    }
}
