using System.Text;
using System.Text.Json;

namespace Node.Engine;

// Readers permit replacement on Windows. Writers own unique sibling temporary
// files, so stale .tmp files and concurrent writers cannot truncate each other.
internal static class AtomicJsonFile
{
    internal static T Read<T>(string path,JsonSerializerOptions options)
    {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,16384,FileOptions.SequentialScan);
        return JsonSerializer.Deserialize<T>(stream,options)??throw new InvalidDataException("Invalid manifest.");
    }

    internal static void Write<T>(string path,T value,JsonSerializerOptions options)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            var bytes=JsonSerializer.SerializeToUtf8Bytes(value,options);
            using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {stream.Write(bytes);stream.Flush(true);}
            Replace(temporary,path,File.Move,Thread.Sleep);
        }
        catch(Exception error)when(error is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"任务元数据写入/替换失败（{Path.GetFileName(path)}）；请检查目录写入/删除权限、只读属性、文件占用及安全软件。",error);
        }
        finally{try{File.Delete(temporary);}catch(IOException){}catch(UnauthorizedAccessException){}}
    }

    // No retry for disk-full or corrupt paths; no attribute/ACL changes and no
    // delete-before-replace fallback. A permanent failure remains a real failure.
    private static void Replace(string temporary,string path,Action<string,string,bool> move,Action<int> delay)
    {
        for(var attempt=0;;attempt++)
        {
            try{move(temporary,path,true);return;}
            catch(Exception error)when(attempt<5&&Retryable(error,path)){delay(50<<attempt);}
        }
    }
    private static bool Retryable(Exception error,string path)
    {
        if(error is IOException)return (error.HResult&0xffff) is 32 or 33;
        if(error is not UnauthorizedAccessException||Directory.Exists(path))return false;
        try{return !File.Exists(path)||(File.GetAttributes(path)&FileAttributes.ReadOnly)==0;}
        catch(IOException){return false;}catch(UnauthorizedAccessException){return false;}
    }
}
