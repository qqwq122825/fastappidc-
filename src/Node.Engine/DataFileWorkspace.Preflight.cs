using System.Diagnostics;
using System.Text;
using Node.Contracts;

namespace Node.Engine;
public sealed partial class DataFileWorkspace
{
    private const int PreloadRows=100_000;
    private static (long Rows,long Bytes,bool Complete) Preload(string path,long length)
    {
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.SequentialScan);
        var buffer=new byte[1024*1024];long rows=0,bytes=0;var pendingCr=false;var tail=false;
        while(rows<PreloadRows)
        {
            var read=stream.Read(buffer);if(read==0)break;
            for(var i=0;i<read;i++)
            {
                var value=buffer[i];bytes++;
                if(value==13){rows++;pendingCr=true;tail=false;}
                else if(value==10){if(pendingCr)pendingCr=false;else rows++;tail=false;}
                else{pendingCr=false;tail=true;}
                if(rows>=PreloadRows)return(rows,bytes,bytes==length);
            }
        }
        if(tail)rows++;
        return(rows,bytes,bytes==length);
    }
    private void StartPreload(Job job)
    {
        if(job.View.Mode!="PreflightOnly_NoBusinessValidation"||job.View.State!="Ready"||job.View.TotalRows>0||job.Runner is { IsCompleted:false })return;
        job.Cancellation?.Dispose();job.Cancellation=CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
        job.Runner=Task.Run(()=>ContinuePreloadAsync(job,job.Cancellation.Token));
    }
    private async Task ContinuePreloadAsync(Job job,CancellationToken token)
    {
        try
        {
            await using var stream=new FileStream(job.SourcePath,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,true);
            var buffer=new byte[1024*1024];long rows=0,bytes=0,nextPublish=PreloadRows;var pendingCr=false;var tail=false;
            while(true)
            {
                var read=await stream.ReadAsync(buffer,token);if(read==0)break;
                for(var i=0;i<read;i++)
                {
                    var value=buffer[i];bytes++;
                    if(value==13){rows++;pendingCr=true;tail=false;}
                    else if(value==10){if(pendingCr)pendingCr=false;else rows++;tail=false;}
                    else{pendingCr=false;tail=true;}
                    if(rows<nextPublish)continue;
                    lock(sync){if(job.View.State!="Ready")return;job.View=job.View with{RowsRead=Math.Max(job.View.RowsRead??0,rows),PreflightBytes=Math.Max(job.View.PreflightBytes,bytes)};Save(job);}nextPublish+=PreloadRows;
                }
            }
            if(tail)rows++;
            var info=new FileInfo(job.SourcePath);if(info.Length!=job.View.TotalBytes||info.LastWriteTimeUtc.Ticks!=job.ModifiedTicks)throw new InvalidDataException("Source changed during preload.");
            lock(sync){if(job.View.State!="Ready")return;job.View=job.View with{RowsRead=rows,TotalRows=rows,PreflightBytes=bytes};Save(job);}
        }
        catch(OperationCanceledException)when(token.IsCancellationRequested){}
        catch(Exception error)
        {
            lock(sync){if(job.View.State=="Ready"){job.View=job.View with{State="Failed",Error="后台分片读取未完成："+error.GetType().Name};Save(job);}}
        }
    }
    // Validate only the first readable account, but preload/count up to100k physical rows
    // so small files expose their exact total before validation begins.
    private DataFileView Prepare(string owner,string id,string source,string name,string kind)
    {
        if(!scanGate.Wait(0))throw new InvalidOperationException("A file task is running.");
        try
        {
            var clock=Stopwatch.StartNew();var info=new FileInfo(source);
            if(info.Length==0)throw new FormatException("文件为空，请选择UTF-8账号----密码TXT。");
            var modified=info.LastWriteTimeUtc.Ticks;var originalLength=info.Length;var buffer=new byte[(int)Math.Min(info.Length,65536)];
            using(var stream=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan))stream.ReadExactly(buffer);
            var complete=buffer.Length==info.Length;var end=buffer.Length;
            if(!complete){var last=Array.FindLastIndex(buffer,b=>b is 10 or 13);if(last>=0)end=last+1;}
            string text;
            try
            {
                var strict=new UTF8Encoding(false,true);
                if(!complete&&end==buffer.Length&&Array.IndexOf(buffer,(byte)10)<0&&Array.IndexOf(buffer,(byte)13)<0)
                {var chars=new char[buffer.Length];strict.GetDecoder().Convert(buffer,chars,false,out _,out var used,out _);text=new string(chars,0,used);}
                else text=strict.GetString(buffer,0,end);
            }
            catch(DecoderFallbackException){throw new FormatException("文件格式检查未通过：请使用UTF-8编码TXT。");}
            var headerEncoding=buffer.AsSpan().StartsWith(new byte[]{239,187,191})?"UTF-8 BOM":"UTF-8";
            text=text.TrimStart('\uFEFF');var checkedRows=0;var lineNumber=0;var delimiterLength=0;
            using(var reader=new StringReader(text))
            {
                string? line;
                while(checkedRows<1&&(line=reader.ReadLine()) is not null)
                {
                    lineNumber++;
                    if(string.IsNullOrWhiteSpace(line))continue;
                    if(!AccountPasswordFormat.TrySplit(Encoding.UTF8.GetBytes(line),out _,out delimiterLength))throw new FormatException($"文件格式检查未通过：第 {lineNumber} 行无法解析为账号----密码（兼容三横线）；账号和密码不能为空。");
                    checkedRows++;
                }
            }
            if(checkedRows==0)throw new FormatException("文件格式检查未找到可解析的账号----密码数据。");
            var preload=Preload(source,originalLength);
            info.Refresh();if(info.LastWriteTimeUtc.Ticks!=modified||info.Length!=originalLength)throw new InvalidDataException("Source changed during preflight.");
            var folder=Folder(owner,id);Directory.CreateDirectory(folder);
            using(File.Create(Path.Combine(folder,"rows.bin"))){}
            foreach(var category in Categories){using var empty=File.Create(Path.Combine(folder,category+".idx"));}
            var job=new Job{Owner=owner,Folder=folder,SourcePath=source,ModifiedTicks=modified,View=new(){Id=id,Name=name,Source=kind,State="Ready",Mode="PreflightOnly_NoBusinessValidation",TotalBytes=info.Length,TotalRows=preload.Complete?preload.Rows:0,RowsRead=preload.Rows,PreflightBytes=preload.Bytes,PreflightRows=checkedRows,HeaderEncoding=headerEncoding,DetectedRecordFormat="账号"+new string('-',delimiterLength)+"密码",Counts=Categories.ToDictionary(c=>c,_=>0L),ElapsedMs=clock.ElapsedMilliseconds,WorkingSetBytes=Environment.WorkingSet}};
            lock(sync)
            {
                foreach(var old in jobs.Values.Where(item=>item.Owner==owner&&item.View.Mode=="PreflightOnly_NoBusinessValidation"&&item.Runner is { IsCompleted:false }))old.Cancellation?.Cancel();
                jobs[owner+":"+id]=job;Save(job);Store(Path.Combine(OwnerRoot(owner),"current.json"),id);
            }
            if(!preload.Complete)StartPreload(job);
            return job.View;
        }
        finally{scanGate.Release();}
    }
}
