using System.Buffers.Binary;
using System.Text.Json;
using Node.Contracts;
namespace Node.Engine.Verification;

/// <summary>Optional bounded result evidence. No credentials; sequential single writer.
/// Empty mock evidence is an8B -1 offset, not a JSON object per row.</summary>
internal sealed class VerificationEvidenceStore : IDisposable
{
    // Only the optional text sidecar is capped. Fixed row/category/timing indexes
    // remain complete, so reaching this limit cannot affect results or exports.
    private const long NormalEvidenceLimitBytes=8L*1024*1024;
    private static readonly byte[] NormalLimitRecord=JsonSerializer.SerializeToUtf8Bytes(new VerificationEvidence(
        BusinessCode:"NORMAL_DETAIL_LIMIT",WebReview:"",Reason:"普通模式明细已达8MiB上限；分类、耗时及导出保留，后续详细原因未记录。"));
    private long normalLimitOffset=-1;
    private readonly FileStream index,data;private readonly byte[] position=new byte[8];
    private readonly Dictionary<VerificationEvidence,long> templates=[];
    private readonly bool detailed;
    public VerificationEvidenceStore(string folder,bool resume=false,bool detailed=false)
    {
        this.detailed=detailed;
        index=new(Path.Combine(folder,"evidence.idx"),resume?FileMode.OpenOrCreate:FileMode.CreateNew,FileAccess.ReadWrite,FileShare.Read,65536);data=new(Path.Combine(folder,"evidence.jsonl"),resume?FileMode.OpenOrCreate:FileMode.CreateNew,FileAccess.ReadWrite,FileShare.Read,65536);
        if(resume){if(data.Length>0){data.Position=data.Length-1;if(data.ReadByte()!=10){var n=(int)Math.Min(16385,data.Length);var tail=new byte[n];data.Position=data.Length-n;data.ReadExactly(tail);var newline=Array.LastIndexOf(tail,(byte)10);data.SetLength(newline<0?0:data.Length-n+newline+1);}}index.Position=index.Length;data.Position=data.Length;}
        // The limit record is always the final line; reuse it across reopenings.
        if(!detailed&&data.Length>=NormalLimitRecord.Length+1)
        {
            var offset=data.Length-NormalLimitRecord.Length-1;data.Position=offset;
            var tail=new byte[NormalLimitRecord.Length];data.ReadExactly(tail);
            if(tail.AsSpan().SequenceEqual(NormalLimitRecord)&&data.ReadByte()==10)normalLimitOffset=offset;
            data.Position=data.Length;
        }
    }
    public void Append(VerificationEvidence? evidence)
    {
        var offset=Store(evidence);
        BinaryPrimitives.WriteInt64LittleEndian(position,offset);index.Write(position);
    }
    public void Replace(long zeroBasedRow,VerificationEvidence? evidence)
    {
        if(zeroBasedRow<0||zeroBasedRow>=index.Length/8)throw new ArgumentOutOfRangeException(nameof(zeroBasedRow));
        var offset=Store(evidence);BinaryPrimitives.WriteInt64LittleEndian(position,offset);
        index.Position=checked(zeroBasedRow*8);index.Write(position);index.Position=index.Length;
    }
    private long Store(VerificationEvidence? evidence)
    {
        long offset=-1;if(evidence is null)return offset;
        evidence=evidence with{SoftwareError=null}; // Software failures live only in errors.txt.
        // Normal mode stores outcomes, not per-request diagnostic prose.
        if(!detailed)evidence=evidence with{BusinessCode=Compact(evidence.BusinessCode,96),WebReview=Compact(evidence.WebReview,64),Reason="",TimeoutDetail="",SoftwareError=null,SpdDiagnostic=""};
        if(evidence.HttpStatus is <100 or >599||evidence.BusinessCode.Length>256||evidence.WebReview.Length>256||evidence.Reason.Length>1024||evidence.TimeoutDetail.Length>1024)throw new InvalidDataException("Verifier evidence exceeds bounded result contract.");
        if(templates.TryGetValue(evidence,out offset))return offset;
        data.Position=data.Length;var bytes=JsonSerializer.SerializeToUtf8Bytes(evidence);if(bytes.Length>16384)throw new InvalidDataException("Verifier evidence too large.");
        if(!detailed&&(normalLimitOffset>=0||data.Length+bytes.Length+1+NormalLimitRecord.Length+1>NormalEvidenceLimitBytes))return NormalLimit();
        offset=data.Position;data.Write(bytes);data.WriteByte(10);
        if(detailed&&templates.Count>=256)templates.Clear();
        if(templates.Count<256)templates[evidence]=offset;
        return offset;
    }
    private long NormalLimit()
    {
        if(normalLimitOffset>=0)return normalLimitOffset;
        // Never rewrite old history, including legacy files already over budget.
        if(data.Length+NormalLimitRecord.Length+1>NormalEvidenceLimitBytes)return -1;
        normalLimitOffset=data.Position;data.Write(NormalLimitRecord);data.WriteByte(10);
        return normalLimitOffset;
    }
    private static string Compact(string value,int limit)
    {
        if(string.IsNullOrWhiteSpace(value))return "";var text=string.Join(' ',value.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries));return text.Length<=limit?text:text[..limit];
    }
    public void Flush(bool durable=false){data.Flush(durable);index.Flush(durable);}
    public void Dispose(){data.Dispose();index.Dispose();}
    public static void Attach(string folder,List<DataFileRow> rows)
    {
        using var index=new FileStream(Path.Combine(folder,"evidence.idx"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite);using var data=new FileStream(Path.Combine(folder,"evidence.jsonl"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite);var pointer=new byte[8];var buffer=new byte[16384];
        for(var i=0;i<rows.Count;i++)
        {
            index.Position=checked((rows[i].LineNumber-1)*8);index.ReadExactly(pointer);var offset=BinaryPrimitives.ReadInt64LittleEndian(pointer);if(offset==-1)continue;if(offset<0||offset>=data.Length)throw new InvalidDataException("Evidence offset invalid.");data.Position=offset;var length=0;var ended=false;
            while(length<buffer.Length){var b=data.ReadByte();if(b<0)break;if(b==10){ended=true;break;}buffer[length++]=(byte)b;}
            if(!ended)throw new InvalidDataException("Evidence boundary invalid.");var evidence=JsonSerializer.Deserialize<VerificationEvidence>(buffer.AsSpan(0,length))??throw new InvalidDataException("Evidence invalid.");var row=rows[i];rows[i]=row with{HttpStatus=evidence.HttpStatus,HttpIsSimulated=evidence.IsSimulated,BusinessCode=evidence.BusinessCode,WebReview=evidence.WebReview,Reason=evidence.Reason.Length>0?evidence.Reason:row.Reason,TimeoutDetail=evidence.TimeoutDetail.Length>0?evidence.TimeoutDetail:row.TimeoutDetail};
        }
    }
}
