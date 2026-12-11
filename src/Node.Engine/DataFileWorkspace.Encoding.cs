using System.Text;

namespace Node.Engine;

internal sealed record UploadTextEncodingResult(string Path,string Label,bool Converted,long OutputBytes);

internal static class UploadTextEncoding
{
    internal const int ProbeBytes=1024*1024;
    private const int BufferBytes=64*1024;
    private const int MaximumConversionLineBytes=4*1024*1024;
    private const int MaximumLoggedFallbackLines=1000;
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private static readonly HashSet<char> CommonCjk=[.."的一是了我不在人有这這他来來个個上们們到时時大地为為子中你说說生年着著就那和要她出也得里裏后後自以会會家可下而过過天去能对對小多然于於心学學么麼之都好看起发發当當没沒成只如事把还還用第样樣道想作种種开開美总總从從无無情己面最女但现現前些所同日手又行意动動方期它头頭经經长長儿兒回位分爱愛老因很给給名法间間知世什两兩次使身者被高已親其进進此话話常与與活正感账号賬號帳號密码密碼邮箱郵箱用户用戶测试測試登入登录登錄"];

    private sealed record Candidate(Encoding Encoding,int Skip,string Label,bool Utf8=false);

    static UploadTextEncoding()=>Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    internal static UploadTextEncodingResult NormalizeUpload(string input,string output,long expectedBytes)=>Normalize(input,output,expectedBytes,true,null,default);
    internal static UploadTextEncodingResult NormalizeLocalCopy(string input,string output,long expectedBytes,Action<long,long,string,bool>? progress=null,CancellationToken cancellationToken=default)=>Normalize(input,output,expectedBytes,false,progress,cancellationToken);

    private static UploadTextEncodingResult Normalize(string input,string output,long expectedBytes,bool consumeInput,Action<long,long,string,bool>? progress,CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if(expectedBytes<=0)throw new FormatException("文件为空，请选择账号----密码TXT。");
        using var source=new FileStream(input,FileMode.Open,FileAccess.Read,FileShare.Read,BufferBytes,FileOptions.SequentialScan);
        if(source.Length!=expectedBytes)throw new InvalidDataException("上传缓存长度与会话记录不一致。");
        var probe=new byte[(int)Math.Min(source.Length,ProbeBytes)];source.ReadExactly(probe);source.Position=0;
        var detected=Detect(probe,probe.Length==source.Length);
        progress?.Invoke(probe.Length,source.Length,detected.Label,false);
        if(detected.Utf8)
        {
            // Preserve the existing quick-start contract: a normal UTF-8 upload is
            // published after the bounded probe, not rescanned from byte zero.
            cancellationToken.ThrowIfCancellationRequested();source.Dispose();progress?.Invoke(expectedBytes,expectedBytes,detected.Label,false);
            if(consumeInput){File.Move(input,output);return new(output,detected.Label,false,expectedBytes);}
            return new(input,detected.Label,false,expectedBytes);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var available=new DriveInfo(Path.GetPathRoot(output)!).AvailableFreeSpace;
        var required=expectedBytes>DataFileWorkspace.MaximumFileBytes/2?DataFileWorkspace.MaximumFileBytes:expectedBytes*2;
        if(available<required+512L*1024*1024)throw new IOException("磁盘空间不足，无法把上传文本转换为UTF-8。");
        var temporary=output+".encoding-"+Guid.NewGuid().ToString("N")+".part";
        try
        {
            source.Position=detected.Skip;
            long lastReported=-BufferBytes;
            void Report(bool force=false)
            {
                if(progress is null)return;
                var processed=Math.Clamp(source.Position,0,source.Length);
                if(!force&&processed-lastReported<4L*1024*1024)return;
                lastReported=processed;progress(processed,source.Length,detected.Label,true);
            }
            Report(true);
            using(var target=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None,BufferBytes,FileOptions.SequentialScan))
            using(var writer=new StreamWriter(target,StrictUtf8,BufferBytes,true))
            {
                MixedConversion? mixed=null;
                if(detected.Label is "GB18030/GBK" or "Big5" or "Windows-1252")
                    mixed=ConvertVariableWidth(source,writer,detected,target,cancellationToken,()=>Report());
                else
                {
                    using var reader=new StreamReader(source,detected.Encoding,false,BufferBytes,true);
                    var chars=new char[BufferBytes];int count;
                    while((count=reader.ReadBlock(chars,0,chars.Length))>0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        writer.Write(chars,0,count);writer.Flush();
                        CheckOutputSize(target);Report();
                    }
                }
                writer.Flush();target.Flush(true);
                CheckOutputSize(target);Report(true);
                if(mixed is {FallbackLines:>0})WriteConversionLog(output,mixed,detected.Label);
            }
            var length=new FileInfo(temporary).Length;
            File.Move(temporary,output);
            source.Dispose();
            if(consumeInput)File.Delete(input);
            progress?.Invoke(expectedBytes,expectedBytes,detected.Label,true);
            var conversionLog=output+".encoding.log";
            var fallbackLines=File.Exists(conversionLog)?ReadSummaryCount(conversionLog,"FallbackLines="):0;
            var skippedLines=File.Exists(conversionLog)?ReadSummaryCount(conversionLog,"SkippedLines="):0;
            var label=skippedLines>0?$"{detected.Label}（混合编码，自动处理{fallbackLines}行，跳过{skippedLines}行）":fallbackLines>0?$"{detected.Label}（混合编码，自动转换{fallbackLines}行）":detected.Label;
            return new(output,label,true,length);
        }
        catch(DecoderFallbackException error){throw new FormatException($"文件无法按{detected.Label}完整解码，请确认原始编码。",error);}
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }

    private sealed record MixedConversion(long FallbackLines,long SkippedLines,List<string> Entries);
    private sealed record DecodedLine(string Text,string Label,bool Skipped=false);

    private static MixedConversion ConvertVariableWidth(FileStream source,StreamWriter writer,Candidate detected,FileStream target,CancellationToken cancellationToken,Action report)
    {
        var buffer=new byte[BufferBytes];using var line=new MemoryStream();
        long lineNumber=1,lineStart=source.Position,fallbackLines=0,skippedLines=0;var entries=new List<string>();var previousCr=false;
        void Append(ReadOnlySpan<byte> bytes)
        {
            if(line.Length+bytes.Length>MaximumConversionLineBytes)throw new FormatException($"第{lineNumber}行超过{MaximumConversionLineBytes/1024/1024}MiB，无法安全转换编码。");
            line.Write(bytes);
        }
        void FlushLine()
        {
            if(line.Length==0)return;
            var raw=line.GetBuffer().AsSpan(0,checked((int)line.Length));var decoded=DecodeLine(raw,detected,lineNumber,lineStart);
            writer.Write(decoded.Text);if(decoded.Skipped)skippedLines++;
            if(decoded.Label!=detected.Label)
            {
                fallbackLines++;
                if(entries.Count<MaximumLoggedFallbackLines)entries.Add($"{lineNumber}\t{lineStart}\t{detected.Label}\t{decoded.Label}");
            }
            line.SetLength(0);
        }
        int count;
        while((count=source.Read(buffer,0,buffer.Length))>0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bufferStart=source.Position-count;var offset=0;
            while(offset<count)
            {
                var relative=buffer.AsSpan(offset,count-offset).IndexOfAny((byte)'\r',(byte)'\n');
                if(relative<0){Append(buffer.AsSpan(offset,count-offset));previousCr=false;break;}
                var delimiter=offset+relative;
                if(delimiter>offset){Append(buffer.AsSpan(offset,delimiter-offset));previousCr=false;}
                var absolute=bufferStart+delimiter;
                if(buffer[delimiter]=='\r')
                {
                    FlushLine();writer.Write('\r');previousCr=true;lineNumber++;lineStart=absolute+1;
                }
                else if(previousCr){writer.Write('\n');previousCr=false;lineStart=absolute+1;}
                else
                {
                    FlushLine();writer.Write('\n');lineNumber++;lineStart=absolute+1;
                }
                offset=delimiter+1;
            }
            writer.Flush();CheckOutputSize(target);report();
        }
        FlushLine();
        return new(fallbackLines,skippedLines,entries);
    }

    private static DecodedLine DecodeLine(ReadOnlySpan<byte> raw,Candidate detected,long line,long offset)
    {
        if(raw.Length==0)return new("",detected.Label);
        if(raw.IndexOfAnyInRange((byte)0x80,byte.MaxValue)>=0&&TryDecode(raw,StrictUtf8,out var utf8))return new(utf8,"UTF-8");
        if(TryDecode(raw,detected.Encoding,out var primary))return new(primary,detected.Label);
        if(TryDecodeMixedSegments(raw,detected,out var mixed,out var mixedLabel))return new(mixed,mixedLabel);
        foreach(var candidate in new[]{
            new Candidate(Encoding.GetEncoding(54936,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback),0,"GB18030/GBK"),
            new Candidate(Encoding.GetEncoding(950,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback),0,"Big5"),
            new Candidate(Encoding.GetEncoding(1252,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback),0,"Windows-1252")})
            if(candidate.Label!=detected.Label&&TryDecode(raw,candidate.Encoding,out var text))return new(text,candidate.Label);
        return new("",$"无法解码，已跳过（行{line}，字节{offset}）",true);
    }

    private static bool TryDecodeMixedSegments(ReadOnlySpan<byte> raw,Candidate detected,out string text,out string label)
    {
        var output=new StringBuilder(raw.Length);var labels=new HashSet<string>();var offset=0;
        while(offset<raw.Length)
        {
            var value=raw[offset];
            if(value<0x80)
            {
                if(value<32&&value!='\t'){text=label="";return false;}
                output.Append((char)value);offset++;continue;
            }
            if(TryUtf8Unit(raw[offset..],3,out var unit,out var length)||TryUtf8Unit(raw[offset..],4,out unit,out length))
            {output.Append(unit);labels.Add("UTF-8");offset+=length;continue;}
            if(TryLegacyUnit(raw[offset..],detected,out unit,out length))
            {output.Append(unit);labels.Add(detected.Label);offset+=length;continue;}
            if(TryUtf8Unit(raw[offset..],2,out unit,out length))
            {output.Append(unit);labels.Add("UTF-8");offset+=length;continue;}
            var decoded=false;
            foreach(var candidate in new[]{
                new Candidate(Encoding.GetEncoding(54936,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback),0,"GB18030/GBK"),
                new Candidate(Encoding.GetEncoding(950,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback),0,"Big5")})
            {
                if(candidate.Label==detected.Label||!TryLegacyUnit(raw[offset..],candidate,out unit,out length))continue;
                output.Append(unit);labels.Add(candidate.Label);offset+=length;decoded=true;break;
            }
            if(decoded)continue;
            var cp1252=Encoding.GetEncoding(1252,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
            if(TryDecode(raw.Slice(offset,1),cp1252,out unit)){output.Append(unit);labels.Add("Windows-1252");offset++;continue;}
            text=label="";return false;
        }
        text=output.ToString();label=string.Join(" + ",labels.OrderBy(value=>value,StringComparer.Ordinal));
        return labels.Count>1&&Score(text)>double.MinValue;
    }

    private static bool TryUtf8Unit(ReadOnlySpan<byte> raw,int expected,out string text,out int length)
    {
        length=raw.IsEmpty?0:raw[0] switch{>=0xC2 and <=0xDF=>2,>=0xE0 and <=0xEF=>3,>=0xF0 and <=0xF4=>4,_=>0};
        if(length!=expected||raw.Length<length||!TryDecode(raw[..length],StrictUtf8,out text)){text="";length=0;return false;}return true;
    }

    private static bool TryLegacyUnit(ReadOnlySpan<byte> raw,Candidate candidate,out string text,out int length)
    {
        length=0;text="";if(raw.Length<2)return false;
        if(candidate.Label=="GB18030/GBK"&&raw.Length>=4&&raw[0] is >=0x81 and <=0xFE&&raw[1] is >=0x30 and <=0x39&&raw[2] is >=0x81 and <=0xFE&&raw[3] is >=0x30 and <=0x39)
            length=4;
        else if(candidate.Label=="GB18030/GBK"&&raw[0] is >=0x81 and <=0xFE&&raw[1] is >=0x40 and <=0xFE and not 0x7F)length=2;
        else if(candidate.Label=="Big5"&&raw[0] is >=0x81 and <=0xFE&&(raw[1] is >=0x40 and <=0x7E||raw[1] is >=0xA1 and <=0xFE))length=2;
        if(length==0||!TryDecode(raw[..length],candidate.Encoding,out text)){length=0;text="";return false;}return true;
    }

    private static bool TryDecode(ReadOnlySpan<byte> raw,Encoding encoding,out string text)
    {
        // Invalid UTF-8 is routine in a legacy file, not an exceptional hot path.
        // Keep partial-probe handling in TryText's streaming decoder unchanged.
        if(ReferenceEquals(encoding,StrictUtf8)&&!System.Text.Unicode.Utf8.IsValid(raw)){text="";return false;}
        try{text=encoding.GetString(raw);return IsReadableText(text);}
        catch(DecoderFallbackException){text="";return false;}
    }

    private static void WriteConversionLog(string output,MixedConversion mixed,string detected)
    {
        var log=output+".encoding.log";using var writer=new StreamWriter(log,false,StrictUtf8);
        writer.WriteLine("Line\tByteOffset\tDetectedEncoding\tUsedEncoding");
        foreach(var entry in mixed.Entries)writer.WriteLine(entry);
        if(mixed.FallbackLines>mixed.Entries.Count)writer.WriteLine($"...\t...\t...\t另有{mixed.FallbackLines-mixed.Entries.Count}行未逐条记录");
        writer.WriteLine($"Summary\tFallbackLines={mixed.FallbackLines}\tSkippedLines={mixed.SkippedLines}\tDetected={detected}\tOutput=UTF-8");
    }

    private static long ReadSummaryCount(string log,string key)
    {
        var summary=File.ReadLines(log).LastOrDefault()??"";var start=summary.IndexOf(key,StringComparison.Ordinal);
        if(start<0)return 0;start+=key.Length;var end=summary.IndexOf('\t',start);return long.TryParse(end<0?summary[start..]:summary[start..end],out var count)?count:0;
    }

    private static void CheckOutputSize(FileStream target)
    {
        if(target.Length>DataFileWorkspace.MaximumFileBytes)throw new IOException("转换后的UTF-8文件超过16GiB上限。");
    }

    private static Candidate Detect(byte[] raw,bool complete)
    {
        if(raw.AsSpan().StartsWith(new byte[]{0xFF,0xFE,0x00,0x00}))return new(new UTF32Encoding(false,false,true),4,"UTF-32 LE BOM");
        if(raw.AsSpan().StartsWith(new byte[]{0x00,0x00,0xFE,0xFF}))return new(new UTF32Encoding(true,false,true),4,"UTF-32 BE BOM");
        if(raw.AsSpan().StartsWith(new byte[]{0xEF,0xBB,0xBF}))return new(StrictUtf8,3,"UTF-8 BOM",true);
        if(raw.AsSpan().StartsWith(new byte[]{0xFF,0xFE}))return new(new UnicodeEncoding(false,false,true),2,"UTF-16 LE BOM");
        if(raw.AsSpan().StartsWith(new byte[]{0xFE,0xFF}))return new(new UnicodeEncoding(true,false,true),2,"UTF-16 BE BOM");
        var utf8=new Candidate(StrictUtf8,0,"UTF-8",true);
        if(TryText(raw,utf8,complete,out _))return utf8;
        var candidates=new List<Candidate>();
        if(raw.Count(value=>value==0)>=Math.Max(2,raw.Length/8))
        {
            candidates.Add(new(new UTF32Encoding(false,false,true),0,"UTF-32 LE"));
            candidates.Add(new(new UTF32Encoding(true,false,true),0,"UTF-32 BE"));
            candidates.Add(new(new UnicodeEncoding(false,false,true),0,"UTF-16 LE"));
            candidates.Add(new(new UnicodeEncoding(true,false,true),0,"UTF-16 BE"));
        }
        candidates.Add(new(Encoding.GetEncoding(54936,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback),0,"GB18030/GBK"));
        candidates.Add(new(Encoding.GetEncoding(950,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback),0,"Big5"));
        candidates.Add(new(Encoding.GetEncoding(1252,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback),0,"Windows-1252"));
        var high=raw.Count(value=>value>=0x80);Candidate? best=null;double bestScore=double.MinValue;
        for(var order=0;order<candidates.Count;order++)
        {
            var candidate=candidates[order];if(!TryText(raw,candidate,complete,out var text))continue;
            var score=Score(text)-order*.001;
            if(candidate.Label=="Windows-1252"&&high is >0 and <=2)score+=2000;
            else if((candidate.Label is "GB18030/GBK" or "Big5")&&high is >0 and <=2)score-=2000;
            if(score>bestScore){bestScore=score;best=candidate;}
        }
        return best??throw new FormatException("无法识别文本编码；支持UTF-8、UTF-16/32、GB18030/GBK、Big5和Windows-1252。");
    }

    private static bool TryText(byte[] raw,Candidate candidate,bool complete,out string text)
    {
        text="";
        try
        {
            var decoder=candidate.Encoding.GetDecoder();var chars=new char[candidate.Encoding.GetMaxCharCount(Math.Max(0,raw.Length-candidate.Skip))];
            decoder.Convert(raw,candidate.Skip,raw.Length-candidate.Skip,chars,0,chars.Length,complete,out _,out var used,out _);text=new string(chars,0,used);
            return IsReadableText(text);
        }
        catch(DecoderFallbackException){return false;}
    }

    private static bool IsReadableText(string text)
    {
        if(text.Length==0)return false;
        var controls=0;var printable=0;
        foreach(var value in text)
        {
            if(value=='\0')return false;
            var whitespace=value is '\r' or '\n' or '\t';
            if(value<32&&!whitespace)controls++;
            if(!char.IsControl(value)||whitespace)printable++;
        }
        return controls<=Math.Max(2,text.Length/200)&&printable/(double)text.Length>=.95;
    }
    private static double Score(string text)
    {
        if(!IsReadableText(text))return double.MinValue;
        var printable=0;var lines=0;var cjk=0;var common=0;
        foreach(var value in text)
        {
            if(!char.IsControl(value)||value is '\r' or '\n' or '\t')printable++;
            if(value is '\r' or '\n')lines++;
            if(value is >= '\u3400' and <= '\u9fff'){cjk++;if(CommonCjk.Contains(value))common++;}
        }
        return Count(text,"----")*1000+Math.Min(lines,1000)*2+Math.Min(cjk,1000)+common*20+printable/(double)text.Length;
    }

    private static int Count(string text,string value)
    {
        int count=0,index=0;while((index=text.IndexOf(value,index,StringComparison.Ordinal))>=0){count++;index+=value.Length;}return count;
    }
}
