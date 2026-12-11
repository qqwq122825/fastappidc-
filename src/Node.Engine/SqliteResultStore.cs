using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using Node.Contracts;
using Node.Engine.Verification;
namespace Node.Engine;

/// <summary>One ordered writer, prepared statements, bounded transactions. Credentials
/// are intentionally stored here; this database and exports must be treated as sensitive.</summary>
internal sealed class SqliteResultStore : IDisposable
{
    internal OrderedCommitObservation? Observation {get;set;}
    private bool pendingWrites;
    private readonly sqlite3_stmt? nativeInsert;
    public long ContentVersion {get;private set;}
    private readonly SqliteConnection db;private SqliteTransaction transaction;private readonly SqliteCommand insert;
    private readonly Dictionary<VerificationEvidence,VerificationEvidence> compactTemplates=[];
    private readonly string folder,task;private readonly bool debug;private FileStream? errors,diagnostics;
    public SqliteResultStore(string folder,string task,bool debug)
    {
        this.folder=folder;this.task=task;this.debug=debug;
        db=Open(folder,false);using(var cmd=db.CreateCommand())
        {
            cmd.CommandText="""
            PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;
            CREATE TABLE results(line INTEGER PRIMARY KEY,account TEXT,password TEXT,result TEXT NOT NULL,
              stage INTEGER CHECK(stage IS NULL OR stage IN (0,1)),http INTEGER,ec INTEGER,hsc TEXT,au TEXT,code TEXT NOT NULL,
              simulated INTEGER NOT NULL,elapsed_ms INTEGER NOT NULL,srp_us INTEGER NOT NULL,timeout_count INTEGER NOT NULL,
              source_offset INTEGER NOT NULL,source_length INTEGER NOT NULL,device_used INTEGER NOT NULL,device_limit INTEGER NOT NULL,error_offset INTEGER,reason_code INTEGER NOT NULL,proxy_id INTEGER NOT NULL,device_id INTEGER NOT NULL,debug_reason TEXT,debug_timeout TEXT,apple_raw_reason TEXT);
            CREATE INDEX results_by_status ON results(result,line);
            CREATE INDEX results_by_account ON results(account,line);
            CREATE TABLE deferred_retries(line INTEGER PRIMARY KEY,queued_utc TEXT NOT NULL,state TEXT NOT NULL,initial_code TEXT NOT NULL,completed_utc TEXT,final_result TEXT);
            CREATE INDEX deferred_retries_by_state ON deferred_retries(state,line); PRAGMA user_version=1;
            """;cmd.ExecuteNonQuery();
        }
        transaction=db.BeginTransaction();insert=db.CreateCommand();insert.Transaction=transaction;
        insert.CommandText="INSERT INTO results VALUES($line,$account,$password,$result,$stage,$http,$ec,$hsc,$au,$code,$simulated,$elapsed,$srp,$timeouts,$offset,$length,$used,$limit,$error,$reason,$proxy,$device,$debugReason,$debugTimeout,$appleRawReason)";
        foreach(var name in new[]{"line","account","password","result","stage","http","ec","hsc","au","code","simulated","elapsed","srp","timeouts","offset","length","used","limit","error","reason","proxy","device","debugReason","debugTimeout","appleRawReason"})insert.Parameters.AddWithValue("$"+name,DBNull.Value);
        insert.Prepare();
        // A/B switch keeps the managed path available for comparison. Both paths use
        // the SAME connection, schema, indexes and FULL-durability transaction.
        if(!string.Equals(Environment.GetEnvironmentVariable("DATAVERIFIER_SQLITE_APPEND_MODE"),"managed",StringComparison.OrdinalIgnoreCase))
        {
            CheckNative(raw.sqlite3_busy_timeout(db.Handle!,30000));
            CheckNative(raw.sqlite3_prepare_v2(db.Handle!,insert.CommandText,out var statement));
            nativeInsert=statement;
        }
    }
    private static SqliteConnection Open(string folder,bool readOnly)
    {var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(folder,"results.sqlite"),Mode=readOnly?SqliteOpenMode.ReadOnly:SqliteOpenMode.ReadWriteCreate,Pooling=false,DefaultTimeout=30}.ToString());db.Open();return db;}
    public void Append(long line,AccountCredentials? credentials,string result,long offset,long length,VerificationEvidence? evidence,int timeouts,int elapsed,int srp,int used,int limit,int reason=0,int proxy=0,int device=0)
    {
        pendingWrites=true;
        evidence=DataFileWorkspace.FilterTimeoutRawReason(evidence,result,debug)??new();
        var retainReason=debug||result is "Other" or "Timeout"||evidence.SoftwareError is not null||evidence.BusinessCode=="USER_STOPPED_UNVERIFIED";
        if(!retainReason)
        {
            var compact=evidence with{Reason="",TimeoutDetail="",SpdDiagnostic=""};
            if(!compactTemplates.TryGetValue(compact,out evidence))
            {evidence=SoftwareDiagnostics.Sanitize(compact);if(compactTemplates.Count<256)compactTemplates.Add(compact,evidence);}
        }
        else evidence=SoftwareDiagnostics.Sanitize(evidence,credentials?.Account??"",credentials?.Password??"");
        var errorOffset=evidence.SoftwareError is {Category:"Fatal"} failure?Log(line,evidence,failure):null;
        if(debug&&evidence.SpdDiagnostic.Length>0)
        {diagnostics??=new(Path.Combine(folder,"diagnostics.txt"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);Write(diagnostics,$"{task}\t{line}\t{Stage(evidence.Stage)}\t{evidence.SpdDiagnostic}\n");}
        var appleRawReason=DataFileWorkspace.AppleRawReason(evidence,result,debug);
        if(nativeInsert is { } statement)
        {
            try
            {
                BindInt(statement,1,line);
                BindText(statement,2,credentials?.Account);
                BindText(statement,3,credentials?.Password);
                BindText(statement,4,result);
                BindInt(statement,5,evidence.Stage);
                BindInt(statement,6,evidence.HttpStatus);
                BindInt(statement,7,evidence.Ec);
                BindText(statement,8,evidence.Hsc);
                BindText(statement,9,evidence.Au);
                BindText(statement,10,evidence.BusinessCode);
                BindInt(statement,11,evidence.IsSimulated?1:0);
                BindInt(statement,12,elapsed);
                BindInt(statement,13,srp);
                BindInt(statement,14,timeouts);
                BindInt(statement,15,offset);
                BindInt(statement,16,length);
                BindInt(statement,17,used);
                BindInt(statement,18,limit);
                BindInt(statement,19,errorOffset);
                BindInt(statement,20,reason);
                BindInt(statement,21,proxy);
                BindInt(statement,22,device);
                BindText(statement,23,retainReason&&evidence.Reason.Length>0?evidence.Reason:null);
                BindText(statement,24,debug?evidence.TimeoutDetail:null);
                BindText(statement,25,appleRawReason.Length>0?appleRawReason:null);
                var rc=raw.sqlite3_step(statement);
                if(rc!=raw.SQLITE_DONE)CheckNative(rc);
            }
            finally{raw.sqlite3_reset(statement);raw.sqlite3_clear_bindings(statement);}
            return;
        }
        // Bind the prepared statement directly: do not allocate a 25-element
        // object array for every committed row. Column order is unchanged.
        var parameters=insert.Parameters;
        parameters[0].Value=(object?)(line)??DBNull.Value;
        parameters[1].Value=(object?)(credentials?.Account)??DBNull.Value;
        parameters[2].Value=(object?)(credentials?.Password)??DBNull.Value;
        parameters[3].Value=(object?)(result)??DBNull.Value;
        parameters[4].Value=(object?)(evidence.Stage)??DBNull.Value;
        parameters[5].Value=(object?)(evidence.HttpStatus)??DBNull.Value;
        parameters[6].Value=(object?)(evidence.Ec)??DBNull.Value;
        parameters[7].Value=(object?)(evidence.Hsc)??DBNull.Value;
        parameters[8].Value=(object?)(evidence.Au)??DBNull.Value;
        parameters[9].Value=(object?)(evidence.BusinessCode)??DBNull.Value;
        parameters[10].Value=(object?)(evidence.IsSimulated?1:0)??DBNull.Value;
        parameters[11].Value=(object?)(elapsed)??DBNull.Value;
        parameters[12].Value=(object?)(srp)??DBNull.Value;
        parameters[13].Value=(object?)(timeouts)??DBNull.Value;
        parameters[14].Value=(object?)(offset)??DBNull.Value;
        parameters[15].Value=(object?)(length)??DBNull.Value;
        parameters[16].Value=(object?)(used)??DBNull.Value;
        parameters[17].Value=(object?)(limit)??DBNull.Value;
        parameters[18].Value=(object?)(errorOffset)??DBNull.Value;
        parameters[19].Value=(object?)(reason)??DBNull.Value;
        parameters[20].Value=(object?)(proxy)??DBNull.Value;
        parameters[21].Value=(object?)(device)??DBNull.Value;
        parameters[22].Value=(object?)(retainReason&&evidence.Reason.Length>0?evidence.Reason:null)??DBNull.Value;
        parameters[23].Value=(object?)(debug?evidence.TimeoutDetail:null)??DBNull.Value;
        parameters[24].Value=(object?)(appleRawReason.Length>0?appleRawReason:null)??DBNull.Value;
        insert.ExecuteNonQuery();
    }
    private void CheckNative(int result)
    {
        if(result!=raw.SQLITE_OK)throw new SqliteException(raw.sqlite3_errmsg(db.Handle!).utf8_to_string(),result,raw.sqlite3_extended_errcode(db.Handle!));
    }
    private void BindInt(sqlite3_stmt statement,int index,long? value)
        =>CheckNative(value is { } number?raw.sqlite3_bind_int64(statement,index,number):raw.sqlite3_bind_null(statement,index));
    private void BindText(sqlite3_stmt statement,int index,string? value)
        =>CheckNative(value is null?raw.sqlite3_bind_null(statement,index):raw.sqlite3_bind_text(statement,index,value));

    public void EnqueueDeferred(long line,string code)
    {
        pendingWrites=true;
        using var command=db.CreateCommand();command.Transaction=transaction;
        command.CommandText="INSERT OR REPLACE INTO deferred_retries(line,queued_utc,state,initial_code,completed_utc,final_result) VALUES($line,$queued,'Pending',$code,NULL,NULL)";
        command.Parameters.AddWithValue("$line",line);command.Parameters.AddWithValue("$queued",DateTimeOffset.UtcNow.ToString("O"));command.Parameters.AddWithValue("$code",code);command.ExecuteNonQuery();
    }
    public void UpdateDeferred(long line,AccountCredentials? credentials,string result,VerificationEvidence? evidence,int timeouts,int elapsed,int srp,int used,int limit,int reason,int proxy,int device)
    {
        pendingWrites=true;
        evidence=DataFileWorkspace.FilterTimeoutRawReason(evidence,result,debug)??new();var retainReason=debug||result is "Other" or "Timeout"||evidence.SoftwareError is not null||evidence.BusinessCode=="USER_STOPPED_UNVERIFIED";
        evidence=SoftwareDiagnostics.Sanitize(evidence,credentials?.Account??"",credentials?.Password??"");
        var errorOffset=evidence.SoftwareError is {Category:"Fatal"} failure?Log(line,evidence,failure):null;
        var appleRawReason=DataFileWorkspace.AppleRawReason(evidence,result,debug);
        using(var command=db.CreateCommand())
        {
            command.Transaction=transaction;command.CommandText="""
            UPDATE results SET result=$result,stage=$stage,http=$http,ec=$ec,hsc=$hsc,au=$au,code=$code,simulated=$simulated,
              elapsed_ms=$elapsed,srp_us=$srp,timeout_count=$timeouts,device_used=$used,device_limit=$limit,error_offset=$error,
              reason_code=$reason,proxy_id=$proxy,device_id=$device,debug_reason=$debugReason,debug_timeout=$debugTimeout,apple_raw_reason=$appleRawReason
            WHERE line=$line
            """;
            object?[] values=[line,result,evidence.Stage,evidence.HttpStatus,evidence.Ec,evidence.Hsc,evidence.Au,evidence.BusinessCode,evidence.IsSimulated?1:0,elapsed,srp,timeouts,used,limit,errorOffset,reason,proxy,device,retainReason&&evidence.Reason.Length>0?evidence.Reason:null,debug?evidence.TimeoutDetail:null,appleRawReason.Length>0?appleRawReason:null];
            var names=new[]{"line","result","stage","http","ec","hsc","au","code","simulated","elapsed","srp","timeouts","used","limit","error","reason","proxy","device","debugReason","debugTimeout","appleRawReason"};
            for(var i=0;i<names.Length;i++)command.Parameters.AddWithValue("$"+names[i],values[i]??DBNull.Value);
            if(command.ExecuteNonQuery()!=1)throw new InvalidDataException("Deferred result row missing.");
        }
        using(var complete=db.CreateCommand())
        {
            complete.Transaction=transaction;complete.CommandText="UPDATE deferred_retries SET state='Completed',completed_utc=$completed,final_result=$result WHERE line=$line";
            complete.Parameters.AddWithValue("$completed",DateTimeOffset.UtcNow.ToString("O"));complete.Parameters.AddWithValue("$result",result);complete.Parameters.AddWithValue("$line",line);
            if(complete.ExecuteNonQuery()!=1)throw new InvalidDataException("Deferred retry row missing.");
        }
        ContentVersion++;
    }
    private long? Log(long line,VerificationEvidence evidence,SoftwareError failure)
    {
        pendingWrites=true;
        if(errors is null){errors=new(Path.Combine(folder,"errors.txt"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);Write(errors,"UTC\tTaskId\tLineNumber\tStage\tCategory\tHTTP\tEC\tHSC\tAU\tErrorType\tHResult\tNativeErrorCode\tExceptionChain\tReason\tRawError\tRawErrorTruncated\n");}
        var offset=errors.Position;
        Write(errors,string.Join('\t',new object?[]{DateTimeOffset.UtcNow.ToString("O"),task,line,Stage(evidence.Stage),failure.Category,evidence.HttpStatus,evidence.Ec,evidence.Hsc,evidence.Au,failure.ErrorType,failure.HResult,failure.NativeErrorCode,failure.ExceptionChain,failure.Reason,failure.RawError,failure.RawErrorTruncated}.Select(x=>string.Concat((x?.ToString()??"").Select(c=>char.IsControl(c)?' ':c))))+"\n");return offset;
    }
    public void LogTaskFailure(Exception error)=>LogTaskFailureAt(error,"Task");
    internal void LogTaskFailureAt(Exception error,string origin)
    {
        var(evidence,failure)=TaskFailureLog.Build(error,origin);
        Log(0,evidence,failure);errors!.Flush(true);
    }
    private static void Write(FileStream stream,string text){var bytes=Encoding.UTF8.GetBytes(text);stream.Write(bytes);}
    internal static string Cell(string value)=>value.Replace("\\","\\\\").Replace("\t","\\t").Replace("\r","\\r").Replace("\n","\\n");
    internal static string Stage(int? stage)=>stage is 0?"init":stage is 1?"complete":"";
    public void Flush()
    {
        // No appended/deferred/log data: keep the current empty transaction.
        // Never skip a dirty commit, weaken FULL durability, or publish early.
        if(!pendingWrites)return;
        using(Observation?.Measure(10)){errors?.Flush(true);diagnostics?.Flush(true);}
        using(Observation?.Measure(11)){transaction.Commit();}
        transaction.Dispose();
        using(Observation?.Measure(12)){transaction=db.BeginTransaction();insert.Transaction=transaction;}
        pendingWrites=false;
    }
    public void Dispose(){nativeInsert?.Dispose();transaction.Dispose();insert.Dispose();db.Dispose();errors?.Dispose();diagnostics?.Dispose();}
    public static long CountCategory(string folder,string category,long afterLine,long maximumLine)
    {
        using var db=Open(folder,true);using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT count(*) FROM results WHERE result=$category AND line>$after AND line<=$maximum";
        cmd.Parameters.AddWithValue("$category",category);cmd.Parameters.AddWithValue("$after",afterLine);cmd.Parameters.AddWithValue("$maximum",maximumLine);
        return (long)cmd.ExecuteScalar()!;
    }

    public static long CountFiltered(string folder,string category,long afterLine,long maximumLine,string query)
    {
        using var db=Open(folder,true);using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT count(*) FROM results WHERE ($category='all' OR result=$category) AND line>$after AND line<=$maximum AND account=$query";
        cmd.Parameters.AddWithValue("$category",category);cmd.Parameters.AddWithValue("$after",afterLine);
        cmd.Parameters.AddWithValue("$maximum",maximumLine);cmd.Parameters.AddWithValue("$query",query);
        return (long)cmd.ExecuteScalar()!;
    }
    public static long Count(string folder){using var db=Open(folder,true);using var cmd=db.CreateCommand();cmd.CommandText="SELECT count(*) FROM results";return (long)cmd.ExecuteScalar()!;}
    public static void ValidatePrefix(string folder,long first,long last,IReadOnlyDictionary<string,long> expected)
    {
        using var db=Open(folder,true);using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT result,count(*) FROM results WHERE line>=$first AND line<=$last GROUP BY result";
        cmd.Parameters.AddWithValue("$first",first);cmd.Parameters.AddWithValue("$last",last);
        var actual=new Dictionary<string,long>();using var reader=cmd.ExecuteReader();
        while(reader.Read())actual.Add(reader.GetString(0),reader.GetInt64(1));
        if(actual.Any(p=>!DataFileWorkspace.Categories.Contains(p.Key))||DataFileWorkspace.Categories.Any(c=>actual.GetValueOrDefault(c)!=expected.GetValueOrDefault(c)))
            throw new InvalidDataException("SQLite committed result prefix is incomplete or category counts conflict.");
    }
    public static List<DataFileRow> Read(string folder,string category,long offset,int limit,long afterLine=-1,long maximumLine=long.MaxValue,string query="")
        => ReadCore(folder,category,offset,limit,afterLine,maximumLine,query,false);
    public static List<DataFileRow> ReadRecent(string folder,string category,long afterLine,long maximumLine,int limit)
        => ReadCore(folder,category,0,limit,afterLine,maximumLine,"",true);
    private static List<DataFileRow> ReadCore(string folder,string category,long offset,int limit,long afterLine,long maximumLine,string query,bool newestFirst)
    {
        if(query.Length>0)EnsureAccountIndex(folder);
        using var db=Open(folder,true);using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT * FROM results WHERE line>$after AND line<=$maximum"+(category=="all"?"":" AND result=$category")+(query.Length>0?" AND account=$query":"")+(newestFirst?" ORDER BY line DESC":" ORDER BY line")+" LIMIT $limit OFFSET $offset";
        if(query.Length>0)cmd.Parameters.AddWithValue("$query",query);
        cmd.Parameters.AddWithValue("$maximum",maximumLine);cmd.Parameters.AddWithValue("$after",afterLine);if(category!="all")cmd.Parameters.AddWithValue("$category",category);cmd.Parameters.AddWithValue("$limit",limit);cmd.Parameters.AddWithValue("$offset",offset);
        using var reader=cmd.ExecuteReader();var rows=new List<DataFileRow>();
        while(reader.Read())
        {
            var status=reader.GetString(3);var basicReason=DataFileWorkspace.MockDetail(reader.GetInt32(19));var reason=reader.IsDBNull(22)?basicReason:reader.GetString(22);var timeout=reader.IsDBNull(23)?"":reader.GetString(23);var appleRaw=reader.FieldCount>24&&!reader.IsDBNull(24)?reader.GetString(24):"";var failure=reader.IsDBNull(18)?null:ReadError(folder,reader.GetInt64(18));
            rows.Add(new(){LineNumber=reader.GetInt64(0),Account=reader.IsDBNull(1)?"":reader.GetString(1),Password=reader.IsDBNull(2)?"":reader.GetString(2),Status=status,Stage=reader.IsDBNull(4)?null:reader.GetInt32(4),HttpStatus=reader.IsDBNull(5)?null:reader.GetInt32(5),Ec=reader.IsDBNull(6)?null:reader.GetInt64(6),Hsc=reader.IsDBNull(7)?null:reader.GetString(7),Au=reader.IsDBNull(8)?null:reader.GetString(8),BusinessCode=reader.GetString(9),HttpIsSimulated=reader.GetInt32(10)!=0,VerificationElapsedMs=reader.GetInt32(11),SrpComputeMicroseconds=reader.GetInt32(12),TimeoutCount=reader.GetInt32(13),ByteOffset=reader.GetInt64(14),ByteLength=reader.GetInt64(15),DeviceUsed=reader.GetInt32(16),DeviceMaxUses=reader.GetInt32(17),ProxyCatalogId=reader.GetInt32(20),DeviceCatalogId=reader.GetInt32(21),TimeoutDetail=timeout,AppleRawReason=appleRaw,SoftwareError=failure,Reason=failure?.Reason??reason,Detail=failure?.Reason??reason});
        }
        return rows;
    }
    private static void EnsureAccountIndex(string folder)
    {
        using(var read=Open(folder,true)){using var check=read.CreateCommand();check.CommandText="SELECT count(*) FROM sqlite_master WHERE type='index' AND name='results_by_account'";if((long)check.ExecuteScalar()!>0)return;}
        // Old SQL histories get this performance index on demand; no business rows rewritten.
        using var write=Open(folder,false);using var create=write.CreateCommand();create.CommandText="CREATE INDEX IF NOT EXISTS results_by_account ON results(account,line)";create.ExecuteNonQuery();
    }
    private static string BusinessReason(string status)=>status switch{"PasswordCorrect"=>"密码正确","PasswordIncorrect"=>"密码错误","TwoFactor"=>"需要二次验证","Locked"=>"账号锁定","NotActivated"=>"未激活","NotExists"=>"账号不存在","Skipped"=>"该账号已验证成功，已跳过","Timeout"=>"请求超时",_=>"其他"};
    private static SoftwareError ReadError(string folder,long offset)
    {
        using var stream=new FileStream(Path.Combine(folder,"errors.txt"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite);stream.Position=offset;using var reader=new StreamReader(stream,Encoding.UTF8);var cells=(reader.ReadLine()??throw new InvalidDataException("Missing software error record")).Split('\t');
        if(cells.Length!=16)throw new InvalidDataException("Invalid software error record");
        static int? Number(string text)=>int.TryParse(text,NumberStyles.Integer,CultureInfo.InvariantCulture,out var number)?number:null;
        return new(){Category=cells[4],ErrorType=cells[9],HResult=Number(cells[10]),NativeErrorCode=Number(cells[11]),ExceptionChain=cells[12],Reason=cells[13],RawError=cells[14],RawErrorTruncated=cells[15]=="True"};
    }
    // One predicate is shared by the count and streaming bundle queries. Never
    // fabricate blank credentials, export structural rows, or inject extra TXT lines.
    private const string BundleCredentialPredicate="result NOT IN ('Empty','InvalidUtf8','TooLong') AND account IS NOT NULL AND account<>'' AND password IS NOT NULL AND password<>'' AND instr(account,char(0))=0 AND instr(password,char(0))=0 AND instr(account,char(9))=0 AND instr(password,char(9))=0 AND instr(account,char(10))=0 AND instr(password,char(10))=0 AND instr(account,char(13))=0 AND instr(password,char(13))=0";
    public static (long Valid,long Rejected) BundleCredentialCounts(string folder,string category,long maximumLine,long minimumLine=1)
    {
        using var db=Open(folder,true);using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT count(*),coalesce(sum(CASE WHEN "+BundleCredentialPredicate+" THEN 1 ELSE 0 END),0) FROM results WHERE result=$category AND line>=$minimum AND line<=$maximum";
        cmd.Parameters.AddWithValue("$category",category);cmd.Parameters.AddWithValue("$minimum",minimumLine);cmd.Parameters.AddWithValue("$maximum",maximumLine);
        using var reader=cmd.ExecuteReader();reader.Read();var total=reader.GetInt64(0);var valid=reader.GetInt64(1);return(valid,total-valid);
    }
    public static async Task ExportBundleCredentials(string folder,string category,Stream output,Stream rejected,CancellationToken token,Action<long,long> progress,long maximumLine,long minimumLine=1)
    {
        using var db=Open(folder,true);using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT line,account,password,result,CASE WHEN "+BundleCredentialPredicate+" THEN 1 ELSE 0 END FROM results WHERE result=$category AND line>=$minimum AND line<=$maximum ORDER BY line";
        cmd.Parameters.AddWithValue("$category",category);cmd.Parameters.AddWithValue("$minimum",minimumLine);cmd.Parameters.AddWithValue("$maximum",maximumLine);
        using var reader=cmd.ExecuteReader();long bytes=0,processed=0;
        while(await reader.ReadAsync(token))
        {
            token.ThrowIfCancellationRequested();
            if(reader.GetInt64(4)!=0)
            {
                var data=Encoding.UTF8.GetBytes(reader.GetString(1)+"----"+reader.GetString(2)+"\r\n");await output.WriteAsync(data,token);bytes+=data.Length;
            }
            else
            {
                var data=Encoding.UTF8.GetBytes(reader.GetInt64(0).ToString(CultureInfo.InvariantCulture)+"\t"+Cell(reader.GetString(3))+"\t"+Cell(reader.IsDBNull(1)?"":reader.GetString(1))+"\t"+Cell(reader.IsDBNull(2)?"":reader.GetString(2))+"\t账号或密码缺失，或包含不能写入账号密码TXT的控制字符；原落库行未修改。\r\n");await rejected.WriteAsync(data,token);
            }
            progress(bytes,++processed);
        }
    }
    public static async Task<long> Export(string folder,string category,Stream output,bool details,CancellationToken token,Action<long,long>? progress,long maximumLine=long.MaxValue,long minimumLine=1)
    {
        long count=0,bytes=0;long offset=minimumLine;
        async Task WriteText(string text){var data=Encoding.UTF8.GetBytes(text);await output.WriteAsync(data,token);bytes+=data.Length;}
        if(details)await WriteText("行号\t账号\t密码\t结果\t阶段\tHTTP\tEC\tHSC\tAU\t业务码\t验证毫秒\tSRP微秒\t超时次数\t原因\t苹果原始原因\r\n");
        while(true)
        {
            token.ThrowIfCancellationRequested();var rows=Read(folder,category,0,500,offset-1,maximumLine);if(rows.Count==0)break;
            foreach(var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if(!details&&(row.Status is "Empty" or "InvalidUtf8" or "TooLong"||row.Account.Length==0||row.Password.Length==0))throw new FormatException($"第{row.LineNumber}行不是有效账号密码，未发布TXT。");
                await WriteText(details?string.Join('\t',new object?[]{row.LineNumber,row.Account,row.Password,row.Status,Stage(row.Stage),row.HttpStatus,row.Ec,row.Hsc,row.Au,row.BusinessCode,row.VerificationElapsedMs,row.SrpComputeMicroseconds,row.TimeoutCount,row.Reason,row.AppleRawReason}.Select(x=>Cell(x?.ToString()??"")))+"\r\n":row.Account+"----"+row.Password+"\r\n");
                count++;progress?.Invoke(bytes,count);
            }
            if(rows[^1].LineNumber==maximumLine)break;
            offset=checked(rows[^1].LineNumber+1);
        }
        return bytes;
    }
}
