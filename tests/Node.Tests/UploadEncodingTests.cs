using OfflineFixtures;
using System.Text;
using Node.Contracts;
using Node.Engine;

internal static class UploadEncodingTests
{
    public static IEnumerable<(string Name,Func<Task> Run)> Cases()
    {
        yield return ("Uploaded non-UTF8 TXT is detected, stream-converted and verified as UTF8",ConvertSupported);
        yield return ("Native local non-UTF8 selection uses a cache copy and preserves original bytes",ConvertLocalCopy);
        yield return ("Local open reports monotonic conversion bytes while standard UTF8 takes the quick path",ReportLocalOpenProgress);
        yield return ("Mixed GBK and UTF8 lines stream-convert with a bounded fallback log",ConvertMixedEncoding);
        yield return ("One line containing UTF8 and GBK segments converts without credential corruption",ConvertIntraLineMixedEncoding);
        yield return ("One undecodable damaged line is logged and skipped without rejecting the large file",SkipDamagedEncodingLine);
        yield return ("Unknown binary upload is rejected without publishing a normalized source",RejectBinary);
    }

    private static async Task ConvertMixedEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);var directory=Path.Combine(Path.GetTempPath(),"node-mixed-encoding-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        try
        {
            var input=Path.Combine(directory,"mixed.txt");var gbk=Encoding.GetEncoding(54936);await using(var output=File.Create(input))
            {
                var line=gbk.GetBytes("测试@example.com----密码123\n");while(output.Length<UploadProbeBytes+65536)await output.WriteAsync(line);
                await output.WriteAsync(Encoding.UTF8.GetBytes("一@example.com----口令456\n"));
            }
            var original=await File.ReadAllBytesAsync(input);using var lab=OfflineWorkspace.Create(Path.Combine(directory,"data"));var ready=lab.StartLocal("self",input,true);
            Check(ready.HeaderEncoding.Contains("混合编码")&&ready.HeaderEncoding.EndsWith("→ UTF-8"),"mixed encoding label: "+ready.HeaderEncoding);
            Check((await File.ReadAllBytesAsync(input)).SequenceEqual(original),"mixed original preserved");
            var normalized=Directory.EnumerateFiles(Path.Combine(directory,"data"),"source.txt",SearchOption.AllDirectories).Single();var text=await File.ReadAllTextAsync(normalized,new UTF8Encoding(false,true));
            Check(text.EndsWith("一@example.com----口令456\n"),"UTF8 fallback line preserved");
            var log=Directory.EnumerateFiles(Path.Combine(directory,"data"),"source.txt.encoding.log",SearchOption.AllDirectories).Single();var report=await File.ReadAllTextAsync(log);
            Check(report.Contains("FallbackLines=1")&&report.Contains("UTF-8")&&!report.Contains("example.com")&&!report.Contains("密码"),"bounded metadata-only conversion log");
        }
        finally{Directory.Delete(directory,true);}
    }

    private static async Task ConvertIntraLineMixedEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);var directory=Path.Combine(Path.GetTempPath(),"node-intraline-encoding-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        try
        {
            var input=Path.Combine(directory,"mixed.txt");var gbk=Encoding.GetEncoding(54936);await using(var output=File.Create(input))
            {
                var line=gbk.GetBytes("测试@example.com----密码123\n");while(output.Length<UploadProbeBytes+65536)await output.WriteAsync(line);
                await output.WriteAsync(Encoding.UTF8.GetBytes("一@example.com----"));await output.WriteAsync(gbk.GetBytes("密码456\n"));
            }
            using var lab=OfflineWorkspace.Create(Path.Combine(directory,"data"));var ready=lab.StartLocal("self",input,true);var normalized=Directory.EnumerateFiles(Path.Combine(directory,"data"),"source.txt",SearchOption.AllDirectories).Single();var text=await File.ReadAllTextAsync(normalized,new UTF8Encoding(false,true));
            Check(text.EndsWith("一@example.com----密码456\n"),"intra-line mixed segments preserved");Check(ready.HeaderEncoding.Contains("混合编码"),"intra-line mixed label");
        }
        finally{Directory.Delete(directory,true);}
    }

    private static async Task SkipDamagedEncodingLine()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);var directory=Path.Combine(Path.GetTempPath(),"node-damaged-encoding-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        try
        {
            var input=Path.Combine(directory,"damaged.txt");var gbk=Encoding.GetEncoding(54936);await using(var output=File.Create(input))
            {
                var line=gbk.GetBytes("测试@example.com----密码123\n");while(output.Length<UploadProbeBytes+65536)await output.WriteAsync(line);
                await output.WriteAsync(new byte[]{0x81,(byte)'\n'});await output.WriteAsync(gbk.GetBytes("末尾@example.com----密码456\n"));
            }
            using var lab=OfflineWorkspace.Create(Path.Combine(directory,"data"));var ready=lab.StartLocal("self",input,true);var normalized=Directory.EnumerateFiles(Path.Combine(directory,"data"),"source.txt",SearchOption.AllDirectories).Single();var text=await File.ReadAllTextAsync(normalized,new UTF8Encoding(false,true));
            Check(text.EndsWith("\n\n末尾@example.com----密码456\n"),"damaged line skipped, following line retained");Check(ready.HeaderEncoding.Contains("跳过1行"),"skip count exposed");
            var log=Directory.EnumerateFiles(Path.Combine(directory,"data"),"*.encoding.log",SearchOption.AllDirectories).Single();var report=await File.ReadAllTextAsync(log);Check(report.Contains("SkippedLines=1")&&!report.Contains("example.com"),"skip metadata only");
        }
        finally{Directory.Delete(directory,true);}
    }

    private const int UploadProbeBytes=1024*1024;

    private static async Task ConvertLocalCopy()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);var directory=Path.Combine(Path.GetTempPath(),"node-local-encoding-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        var input=Path.Combine(directory,"local.txt");var original=Encoding.GetEncoding(54936).GetBytes("本地@example.com----密码123\n");await File.WriteAllBytesAsync(input,original);
        using var lab=OfflineWorkspace.Create(Path.Combine(directory,"data"));var ready=lab.StartLocal("self",input,true);
        Check(ready.HeaderEncoding=="GB18030/GBK → UTF-8"&&ready.Source=="LocalConverted","local encoding label");
        Check((await File.ReadAllBytesAsync(input)).SequenceEqual(original),"original local file bytes unchanged");
        var normalized=Directory.EnumerateFiles(Path.Combine(directory,"data"),"source.txt",SearchOption.AllDirectories).Single();
        Check(await File.ReadAllTextAsync(normalized)=="本地@example.com----密码123\n","local cache normalized");
    }

    private static async Task ReportLocalOpenProgress()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);var directory=Path.Combine(Path.GetTempPath(),"node-encoding-progress-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        try
        {
            var gbk=Encoding.GetEncoding(54936);var converted=Path.Combine(directory,"converted.txt");await using(var output=File.Create(converted)){var line=gbk.GetBytes("进度@example.com----密码123\n");while(output.Length<12*1024*1024)await output.WriteAsync(line);}
            var samples=new List<(long Processed,long Total,string Encoding,bool Converting)>();using(var lab=OfflineWorkspace.Create(Path.Combine(directory,"data1")))lab.StartLocal("self",converted,true,(processed,total,encoding,converting)=>samples.Add((processed,total,encoding,converting)));
            var converting=samples.Where(item=>item.Converting).ToArray();Check(converting.Length>=2&&converting[^1].Processed==converting[^1].Total&&converting.Zip(converting.Skip(1)).All(pair=>pair.First.Processed<=pair.Second.Processed),"conversion progress monotonic and complete");
            var utf8=Path.Combine(directory,"utf8.txt");await File.WriteAllTextAsync(utf8,"user@example.com----password\n",new UTF8Encoding(false));var quick=new List<(long Processed,long Total,bool Converting)>();using(var lab=OfflineWorkspace.Create(Path.Combine(directory,"data2")))lab.StartLocal("self",utf8,true,(processed,total,_,converting)=>quick.Add((processed,total,converting)));
            Check(quick.Count>=2&&quick.All(item=>!item.Converting)&&quick[^1].Processed==quick[^1].Total,"standard UTF8 quick path reports no conversion");
        }
        finally{Directory.Delete(directory,true);}
    }

    private static async Task ConvertSupported()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        const string simplified="用户@example.com----密码123\n";
        var cases=new (string Name,byte[] Raw,string Label,string Text)[]
        {
            ("utf8",Encoding.UTF8.GetBytes(simplified),"UTF-8",simplified),
            ("utf8bom",Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(simplified)).ToArray(),"UTF-8 BOM",simplified),
            ("gb18030",Encoding.GetEncoding(54936).GetBytes(simplified),"GB18030/GBK → UTF-8",simplified),
            ("big5",Encoding.GetEncoding(950).GetBytes("帳號@example.com----密碼123\n"),"Big5 → UTF-8","帳號@example.com----密碼123\n"),
            ("utf16",Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(simplified)).ToArray(),"UTF-16 LE BOM → UTF-8",simplified),
            ("utf32",Encoding.UTF32.GetPreamble().Concat(Encoding.UTF32.GetBytes(simplified)).ToArray(),"UTF-32 LE BOM → UTF-8",simplified),
            ("cp1252",Encoding.GetEncoding(1252).GetBytes("user@example.com----Päss\n"),"Windows-1252 → UTF-8","user@example.com----Päss\n")
        };
        foreach(var item in cases)
        {
            var directory=Path.Combine(Path.GetTempPath(),"node-upload-encoding-"+Guid.NewGuid().ToString("N"));
            using var lab=OfflineWorkspace.Create(directory);var upload=lab.CreateUpload("self",new(){Name=item.Name+".txt",Size=item.Raw.Length});
            var split=Math.Max(1,item.Raw.Length/3);long offset=0;
            while(offset<item.Raw.Length)
            {
                var length=(int)Math.Min(split,item.Raw.Length-offset);using var part=new MemoryStream(item.Raw,(int)offset,length,false);
                upload=await lab.AppendChunkAsync("self",upload.Id,offset,part,default);offset+=length;
            }
            var ready=lab.FinishUpload("self",upload.Id,true);Check(ready.HeaderEncoding==item.Label,$"{item.Name} label: {ready.HeaderEncoding}");
            var saved=lab.Upload("self",upload.Id);Check(saved.SourceEncoding.Length>0&&saved.EncodingConverted==item.Label.Contains('→'),item.Name+" metadata");
            var source=Directory.EnumerateFiles(directory,"source.txt",SearchOption.AllDirectories).Single();var normalized=await File.ReadAllBytesAsync(source);
            Check(!saved.EncodingConverted||!normalized.AsSpan().StartsWith(new byte[]{0xEF,0xBB,0xBF}),item.Name+" converted without BOM");
            Check(new UTF8Encoding(false,true).GetString(normalized).TrimStart('\uFEFF')==item.Text,item.Name+" exact text");
            if(!saved.EncodingConverted)Check(normalized.SequenceEqual(item.Raw),item.Name+" UTF8 bytes unchanged");
            Check(saved.NormalizedSize==normalized.LongLength&&ready.TotalBytes==normalized.LongLength,item.Name+" normalized size");
            var task=lab.StartSimulation("self",ready.Id,new(){Concurrency=1,DelayMs=1,ValidateRowFormat=true,SuccessPercent=100});
            var deadline=DateTime.UtcNow.AddSeconds(10);while(task.State=="Running"){Check(DateTime.UtcNow<deadline,item.Name+" completion timeout");await Task.Delay(10);task=lab.Get("self",task.Id);}
            Check(task.State=="Completed"&&task.RowsCommitted==1,item.Name+" downstream verification");
        }
    }

    private static async Task RejectBinary()
    {
        var directory=Path.Combine(Path.GetTempPath(),"node-upload-binary-"+Guid.NewGuid().ToString("N"));using var lab=OfflineWorkspace.Create(directory);
        var raw=Enumerable.Range(0,256).Select(value=>(byte)value).ToArray();var upload=lab.CreateUpload("self",new(){Name="binary.txt",Size=raw.Length});
        await lab.AppendChunkAsync("self",upload.Id,0,new MemoryStream(raw),default);var rejected=false;
        try{lab.FinishUpload("self",upload.Id,true);}catch(FormatException){rejected=true;}
        Check(rejected,"binary must be rejected");Check(!Directory.EnumerateFiles(directory,"source.txt",SearchOption.AllDirectories).Any(),"binary source not published");
        Check(Directory.EnumerateFiles(directory,"source.part",SearchOption.AllDirectories).Single() is not null,"raw upload remains retryable");
    }

    private static void Check(bool value,string message){if(!value)throw new InvalidOperationException(message);}
}
