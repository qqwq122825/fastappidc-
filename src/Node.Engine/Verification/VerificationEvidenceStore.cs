using System.Buffers.Binary;
using System.Text.Json;
using Node.Contracts;
namespace Node.Engine.Verification;

/// <summary>Optional bounded result evidence. No credentials; sequential single writer.
/// Empty mock evidence is an8B -1 offset, not a JSON object per row.</summary>
internal sealed class VerificationEvidenceStore : IDisposable
{
    private readonly FileStream index,data;private readonly byte[] position=new byte[8];
    private readonly Dictionary<VerificationEvidence,long> templates=[];
    public VerificationEvidenceStore(string folder)
    {
        index=new(Path.Combine(folder,"evidence.idx"),FileMode.CreateNew,FileAccess.Write,FileShare.Read,65536);data=new(Path.Combine(folder,"evidence.jsonl"),FileMode.CreateNew,FileAccess.Write,FileShare.Read,65536);
    }
    public void Append(VerificationEvidence? evidence)
    {
        long offset=-1;
        if(evidence is not null)
        {
            if(evidence.HttpStatus is <100 or >599||evidence.BusinessCode.Length>256||evidence.WebReview.Length>256||evidence.Reason.Length>1024||evidence.TimeoutDetail.Length>1024)throw new InvalidDataException("Verifier evidence exceeds bounded result contract.");
            if(!templates.TryGetValue(evidence,out offset))
            {
                var bytes=JsonSerializer.SerializeToUtf8Bytes(evidence);if(bytes.Length>16384)throw new InvalidDataException("Verifier evidence too large.");offset=data.Position;data.Write(bytes);data.WriteByte(10);
                if(templates.Count>=256)templates.Clear();templates[evidence]=offset;
            }
        }
        BinaryPrimitives.WriteInt64LittleEndian(position,offset);index.Write(position);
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
