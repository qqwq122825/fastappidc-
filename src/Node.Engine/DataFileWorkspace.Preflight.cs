using System.Diagnostics;
using System.Text;
using Node.Contracts;

namespace Node.Engine;
public sealed partial class DataFileWorkspace
{
    // Kept as a compatibility hook for persisted Ready manifests. Selecting a
    // file must never start a reader; the validation producer owns all reads.
    private void StartPreload(Job job)
    {
        _ = job;
    }
    // Register the immutable source and validate one bounded sample only. Row
    // reading/counting starts exclusively after StartSimulation is clicked.
    private DataFileView Prepare(string owner,string id,string source,string name,string kind,string? sourceEncoding=null)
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
            var headerEncoding=sourceEncoding??(buffer.AsSpan().StartsWith(new byte[]{239,187,191})?"UTF-8 BOM":"UTF-8");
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
            info.Refresh();if(info.LastWriteTimeUtc.Ticks!=modified||info.Length!=originalLength)throw new InvalidDataException("Source changed during preflight.");
            var folder=Folder(owner,id);Directory.CreateDirectory(folder);
            using(File.Create(Path.Combine(folder,"rows.bin"))){}
            foreach(var category in Categories){using var empty=File.Create(Path.Combine(folder,category+".idx"));}
            var job=new Job{Owner=owner,Folder=folder,SourcePath=source,ModifiedTicks=modified,View=new(){Id=id,Name=name,Source=kind,State="Ready",Mode="PreflightOnly_NoBusinessValidation",TotalBytes=info.Length,TotalRows=0,RowsRead=0,PreflightBytes=0,PreflightRows=checkedRows,HeaderEncoding=headerEncoding,DetectedRecordFormat="账号"+new string('-',delimiterLength)+"密码",Counts=Categories.ToDictionary(c=>c,_=>0L),ElapsedMs=clock.ElapsedMilliseconds,WorkingSetBytes=Environment.WorkingSet}};
            lock(sync)
            {
                foreach(var old in jobs.Values.Where(item=>item.Owner==owner&&item.View.Mode=="PreflightOnly_NoBusinessValidation"&&item.Runner is { IsCompleted:false }))old.Cancellation?.Cancel();
                jobs[owner+":"+id]=job;Save(job);Store(Path.Combine(OwnerRoot(owner),"current.json"),id);
            }
            return job.View;
        }
        finally{scanGate.Release();}
    }
}
