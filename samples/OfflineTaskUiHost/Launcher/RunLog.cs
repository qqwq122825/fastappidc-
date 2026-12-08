using System.Threading.Channels;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Node.Host;

/// <summary>Small operator log. Never pass credentials, request bodies, headers or proxy URLs.</summary>
internal static partial class RunLog
{
    private const long RotateBytes=8L*1024*1024;
    private static readonly object Sync=new();
    private sealed record Entry(string Root,string Line,TaskCompletionSource? Barrier=null);
    private static readonly Channel<Entry> queue=Channel.CreateBounded<Entry>(new BoundedChannelOptions(1024){SingleReader=true,FullMode=BoundedChannelFullMode.Wait});
    private static readonly Task writer=Task.Run(WriteLoopAsync);
    private static long dropped,writtenBatches;
    internal static long WrittenBatches=>Interlocked.Read(ref writtenBatches);
    public static long DroppedEntries=>Interlocked.Read(ref dropped);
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
            string root,processRole;lock(Sync){root=configuredRoot??DefaultRoot();processRole=role;}
            var timestamp=DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss.fff zzz",System.Globalization.CultureInfo.InvariantCulture);
            var line=$"{timestamp}\tpid={Environment.ProcessId}\trole={Clean(processRole,32)}\t{level}\t{Clean(area,48)}\t{Clean(action,80)}";
            var safe=Clean(detail,1200);if(safe.Length>0)line+="\t"+safe;
            if(!queue.Writer.TryWrite(new(root,line)))Interlocked.Increment(ref dropped);
        }
        catch{Interlocked.Increment(ref dropped);}
    }
    public static async Task<bool> FlushAsync(TimeSpan timeout)
    {
        using var stop=new CancellationTokenSource(timeout);var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try{string root;lock(Sync)root=configuredRoot??DefaultRoot();await queue.Writer.WriteAsync(new(root,"",done),stop.Token);await done.Task.WaitAsync(stop.Token);return true;}
        catch(OperationCanceledException){return false;}
    }
    private static async Task WriteLoopAsync()
    {
        var batch=new List<Entry>(128);
        while(await queue.Reader.WaitToReadAsync())
        {
            if(!queue.Reader.TryRead(out var first))continue;
            batch.Clear();batch.Add(first);
            // No timer/heartbeat writes when idle. A normal burst is one append;
            // errors and explicit shutdown barriers skip this collection delay.
            if(first.Barrier is null&&!IsError(first))await Task.Delay(1000);
            while(batch.Count<128&&batch[^1].Barrier is null&&queue.Reader.TryRead(out var next))batch.Add(next);
            foreach(var group in batch.GroupBy(entry=>entry.Root))
            {
                var lines=group.Where(entry=>entry.Barrier is null).ToArray();
                try
                {
                    var path=Path.Combine(group.Key,"run.log");
                    if(lines.Length==0&&!File.Exists(path))continue;
                    Directory.CreateDirectory(group.Key);
                    using var crossProcess=new Mutex(false,"Local\\NodeController.RunLog");var entered=false;
                    try
                    {
                        try{entered=crossProcess.WaitOne(TimeSpan.FromSeconds(2));}catch(AbandonedMutexException){entered=true;}
                        if(!entered){Interlocked.Add(ref dropped,lines.Length);continue;}
                        if(File.Exists(path)&&new FileInfo(path).Length>=RotateBytes)File.Move(path,Path.Combine(group.Key,"run.previous.log"),true);
                        using var stream=new FileStream(path,FileMode.Append,FileAccess.Write,FileShare.ReadWrite|FileShare.Delete,16384,FileOptions.None);
                        foreach(var entry in lines){var bytes=new UTF8Encoding(false).GetBytes(entry.Line+Environment.NewLine);stream.Write(bytes);}
                        stream.Flush(group.Any(entry=>entry.Barrier is not null||IsError(entry)));
                        if(lines.Length>0)Interlocked.Increment(ref writtenBatches);
                    }
                    finally{if(entered)crossProcess.ReleaseMutex();}
                }
                catch{Interlocked.Add(ref dropped,lines.Length);}
            }
            // A barrier observes all preceding entries, including other roots.
            foreach(var entry in batch)entry.Barrier?.TrySetResult();
        }
    }
    private static bool IsError(Entry entry)=>entry.Line.Contains("\tERROR\t",StringComparison.Ordinal);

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
