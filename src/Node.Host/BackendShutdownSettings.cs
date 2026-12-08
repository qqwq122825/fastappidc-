using System.Text.Json;
namespace Node.Host;

internal sealed record BackendShutdownSettings
{
    public bool ForceKillOnClose {get;init;}=true;
    public int GraceWaitSeconds {get;init;}=5;
    internal void Validate()
    {if(GraceWaitSeconds is <1 or >60)throw new ArgumentOutOfRangeException(nameof(GraceWaitSeconds),"关闭等待时间必须为1..60秒。");}
}
internal sealed class BackendShutdownSettingsStore(string directory)
{
    private string FilePath=>Path.Combine(directory,"launcher-shutdown.json");
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){WriteIndented=true};
    internal BackendShutdownSettings Load()
    {
        if(!File.Exists(FilePath))return new();
        if(new FileInfo(FilePath).Length>65536)throw new InvalidDataException("退出设置文件超出大小上限。");
        var value=JsonSerializer.Deserialize<BackendShutdownSettings>(File.ReadAllBytes(FilePath),Json)??throw new InvalidDataException("退出设置为空。");
        value.Validate();return value;
    }
    internal void Save(BackendShutdownSettings value)
    {
        value.Validate();Directory.CreateDirectory(directory);var temporary=FilePath+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{File.WriteAllBytes(temporary,JsonSerializer.SerializeToUtf8Bytes(value,Json));File.Move(temporary,FilePath,true);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
}
