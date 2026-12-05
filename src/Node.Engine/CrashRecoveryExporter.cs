using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Node.Contracts;

namespace Node.Engine;

public sealed record CrashRecoveryExportResult(string ZipPath,long Rows,IReadOnlyDictionary<string,long> Categories);

/// <summary>Read-only, source-file-independent export of rows already committed to a task SQLite database.</summary>
public static class CrashRecoveryExporter
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){PropertyNameCaseInsensitive=true};
    private static readonly string[] OrderedCategories=["PasswordCorrect","PasswordIncorrect","NotActivated","Locked","TwoFactor","NotExists","Timeout","Other","Skipped","Parsed","Empty","InvalidUtf8","TooLong"];
    private static string CategoryName(string value)=>value switch
    {
        "PasswordCorrect"=>"密码正确","PasswordIncorrect"=>"密码错误","NotActivated"=>"未激活","Locked"=>"锁定",
        "TwoFactor"=>"双重验证","NotExists"=>"不存在","Timeout"=>"超时","Other"=>"其他","Skipped"=>"已跳过",
        "Parsed"=>"仅解析","Empty"=>"空行","InvalidUtf8"=>"编码错误","TooLong"=>"行过长",_=>value
    };

    public static async Task<CrashRecoveryExportResult> ExportTaskAsync(string dataRoot,string taskFolder,CancellationToken token=default)
    {
        dataRoot=Path.GetFullPath(dataRoot);taskFolder=Path.GetFullPath(taskFolder);
        var tasksRoot=Path.Combine(dataRoot,"tasks")+Path.DirectorySeparatorChar;
        if(!taskFolder.StartsWith(tasksRoot,StringComparison.OrdinalIgnoreCase))throw new ArgumentException("只能导出当前 data\\tasks 内的任务。");
        var manifestPath=Path.Combine(taskFolder,"job.json");var databasePath=Path.Combine(taskFolder,"results.sqlite");
        if(!File.Exists(manifestPath)||!File.Exists(databasePath))throw new FileNotFoundException("任务缺少 job.json 或 results.sqlite，无法恢复导出。");
        using var document=JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath,token));
        if(!document.RootElement.TryGetProperty("view",out var viewJson))throw new InvalidDataException("job.json 缺少 view。");
        var view=viewJson.Deserialize<DataFileView>(Json)??throw new InvalidDataException("job.json 的 view 无效。");
        var counts=ReadCounts(databasePath);var rows=counts.Values.Sum();
        if(rows==0)throw new InvalidOperationException("该任务还没有已经落库的数据。");
        var outputRoot=Path.Combine(dataRoot,"recovery-exports");Directory.CreateDirectory(outputRoot);
        var stamp=DateTimeOffset.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff");var shortId=view.Id.Length>8?view.Id[..8]:view.Id;
        var final=Path.Combine(outputRoot,$"{stamp}_{SafeName(view.Name)}_{shortId}_闪退恢复全部分类({rows}).zip");var partial=final+".partial";
        if(File.Exists(partial))File.Delete(partial);
        try
        {
            await using(var file=new FileStream(partial,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,true))
            using(var zip=new ZipArchive(file,ZipArchiveMode.Create,true,Encoding.UTF8))
            {
                var manifest=zip.CreateEntry("恢复说明.txt",CompressionLevel.Fastest);
                await using(var output=manifest.Open())
                await WriteAsync(output,$"任务：{view.Name}\r\n任务ID：{view.Id}\r\n原状态：{view.State}\r\nSQLite已恢复行数：{rows}\r\n导出时间：{DateTimeOffset.Now:O}\r\n说明：本ZIP只读取results.sqlite中已经提交的数据，不依赖原始TXT。业务详情含全部落库行；各分类目录按实际结果拆分。\r\n注意：ZIP含明文账号密码，请妥善保管。\r\n",token);

                var all=zip.CreateEntry($"全部数据_业务详情({rows}).txt",CompressionLevel.Optimal);
                await using(var output=all.Open())await SqliteResultStore.Export(taskFolder,"all",output,true,token,null);
                foreach(var category in OrderedCategories.Where(c=>counts.GetValueOrDefault(c)>0).Concat(counts.Keys.Where(c=>!OrderedCategories.Contains(c,StringComparer.Ordinal)).OrderBy(c=>c,StringComparer.Ordinal)))
                {
                    token.ThrowIfCancellationRequested();var count=counts[category];var name=CategoryName(category);
                    var details=zip.CreateEntry($"分类业务详情/{name}({count})_业务详情.txt",CompressionLevel.Optimal);
                    await using(var output=details.Open())await SqliteResultStore.Export(taskFolder,category,output,true,token,null);
                    var credentialCount=CountCredentials(databasePath,category);
                    if(credentialCount>0)
                    {
                        var credentials=zip.CreateEntry($"分类账号密码/{name}({credentialCount})_账号密码.txt",CompressionLevel.Optimal);
                        await using var output=credentials.Open();await ExportCredentialsAsync(databasePath,category,output,token);
                    }
                }
            }
            File.Move(partial,final);return new(final,rows,counts);
        }
        catch{try{if(File.Exists(partial))File.Delete(partial);}catch{}throw;}
    }

    private static Dictionary<string,long> ReadCounts(string database)
    {
        using var db=Open(database);using var cmd=db.CreateCommand();cmd.CommandText="SELECT result,count(*) FROM results GROUP BY result";using var reader=cmd.ExecuteReader();var result=new Dictionary<string,long>(StringComparer.Ordinal);
        while(reader.Read())result[reader.GetString(0)]=reader.GetInt64(1);return result;
    }
    private static long CountCredentials(string database,string category)
    {using var db=Open(database);using var cmd=db.CreateCommand();cmd.CommandText="SELECT count(*) FROM results WHERE result=$result AND account IS NOT NULL AND account<>'' AND password IS NOT NULL AND password<>''";cmd.Parameters.AddWithValue("$result",category);return (long)cmd.ExecuteScalar()!;}
    private static async Task ExportCredentialsAsync(string database,string category,Stream output,CancellationToken token)
    {
        using var db=Open(database);using var cmd=db.CreateCommand();cmd.CommandText="SELECT account,password FROM results WHERE result=$result AND account IS NOT NULL AND account<>'' AND password IS NOT NULL AND password<>'' ORDER BY line";cmd.Parameters.AddWithValue("$result",category);using var reader=cmd.ExecuteReader();
        while(await reader.ReadAsync(token))await WriteAsync(output,reader.GetString(0)+"----"+reader.GetString(1)+"\r\n",token);
    }
    private static SqliteConnection Open(string database)
    {var db=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=database,Mode=SqliteOpenMode.ReadOnly,Pooling=false,DefaultTimeout=30}.ToString());db.Open();return db;}
    private static async Task WriteAsync(Stream output,string value,CancellationToken token)=>await output.WriteAsync(Encoding.UTF8.GetBytes(value),token);
    private static string SafeName(string value)
    {var name=Path.GetFileNameWithoutExtension(value);foreach(var c in Path.GetInvalidFileNameChars())name=name.Replace(c,'_');return string.IsNullOrWhiteSpace(name)?"任务":name[..Math.Min(60,name.Length)];}
}
