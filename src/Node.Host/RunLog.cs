using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Node.Host;

/// <summary>Small operator log. Never pass credentials, request bodies, headers or proxy URLs.</summary>
internal static partial class RunLog
{
    private const long RotateBytes=8L*1024*1024;
    private static readonly object Sync=new();
    private static string role="process";
    private static string? configuredRoot;
    public static string PathName=>Path.Combine(configuredRoot??DefaultRoot(),"run.log");

    public static void Initialize(string processRole,string? dataRoot=null)
    {
        lock(Sync){role=Clean(processRole,32);configuredRoot=string.IsNullOrWhiteSpace(dataRoot)?DefaultRoot():Path.GetFullPath(dataRoot);}
        Info("process","start",$"build={Node.Contracts.HealthInfo.CurrentBuild}");
    }

    public static void Info(string area,string action,string detail="")=>Write("INFO",area,action,detail);
    public static void Warn(string area,string action,string detail="")=>Write("WARN",area,action,detail);
    public static void Error(string area,string action,Exception error,string detail="")
        =>Write("ERROR",area,action,$"type={error.GetType().Name} hresult=0x{error.HResult:X8}"+(detail.Length==0?"":" "+detail));

    private static string DefaultRoot()
    {
        var configured=Environment.GetEnvironmentVariable("NODE_DATA_DIR");
        return Path.GetFullPath(string.IsNullOrWhiteSpace(configured)?Path.Combine(AppContext.BaseDirectory,"data"):configured);
    }

    private static void Write(string level,string area,string action,string detail)
    {
        try
        {
            lock(Sync)
            {
                var root=configuredRoot??DefaultRoot();Directory.CreateDirectory(root);var path=Path.Combine(root,"run.log");
                using var crossProcess=new Mutex(false,"Local\\NodeController.RunLog");var entered=false;
                try
                {
                    try{entered=crossProcess.WaitOne(TimeSpan.FromSeconds(2));}catch(AbandonedMutexException){entered=true;}
                    if(!entered)return;
                    if(File.Exists(path)&&new FileInfo(path).Length>=RotateBytes)
                        File.Move(path,Path.Combine(root,"run.previous.log"),true);
                    var timestamp=DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss.fff zzz",System.Globalization.CultureInfo.InvariantCulture);
                    var line=$"{timestamp}\tpid={Environment.ProcessId}\trole={Clean(role,32)}\t{level}\t{Clean(area,48)}\t{Clean(action,80)}";
                    var safe=Clean(detail,1200);if(safe.Length>0)line+="\t"+safe;
                    using var stream=new FileStream(path,FileMode.Append,FileAccess.Write,FileShare.ReadWrite,4096,FileOptions.WriteThrough);
                    var bytes=new UTF8Encoding(false).GetBytes(line+Environment.NewLine);stream.Write(bytes);stream.Flush(true);
                }
                finally{if(entered)crossProcess.ReleaseMutex();}
            }
        }
        catch{ /* Logging must never stop validation or export. */ }
    }

    private static string Clean(string value,int limit)
    {
        if(string.IsNullOrWhiteSpace(value))return "";
        var text=value.Replace('\r',' ').Replace('\n',' ').Replace('\t',' ').Trim();
        text=Email().Replace(text,"<email>");
        text=Secret().Replace(text,"$1=<redacted>");
        text=UrlQuery().Replace(text,"$1?<redacted>");
        text=AccountLine().Replace(text,"<account-line-redacted>");
        return text.Length<=limit?text:text[..limit]+"…";
    }

    [GeneratedRegex(@"(?i)(?<![\w.+-])[\w.+-]+@[\w.-]+\.[A-Z]{2,}(?![\w.-])",RegexOptions.CultureInvariant)]private static partial Regex Email();
    [GeneratedRegex(@"(?i)\b(token|password|passwd|secret|authorization|cookie|api[_-]?key)\s*[:=]\s*[^\s;]+",RegexOptions.CultureInvariant)]private static partial Regex Secret();
    [GeneratedRegex(@"(https?://[^\s?]+)\?[^\s]+",RegexOptions.CultureInvariant)]private static partial Regex UrlQuery();
    [GeneratedRegex(@"\S+---+\S+",RegexOptions.CultureInvariant)]private static partial Regex AccountLine();
}
