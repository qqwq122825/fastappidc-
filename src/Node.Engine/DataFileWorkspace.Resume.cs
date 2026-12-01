using System.Buffers.Binary;
using System.Text.Json;
using Node.Contracts;
using Node.Engine.Verification;

namespace Node.Engine;
public sealed partial class DataFileWorkspace
{
    private static async Task RestoreSuccessTailAsync(Job job,AccountSuccessIndex index,long from,long through,CancellationToken token)
    {
        if(from>through)return;
        using var selected=File.OpenRead(Path.Combine(job.Folder,"PasswordCorrect.idx"));using var records=File.OpenRead(Path.Combine(job.Folder,"rows.bin"));using var source=File.OpenRead(job.SourcePath);using var keys=new AccountKeyReader();
        var pointer=new byte[8];var record=new byte[32];var bytes=new byte[MaximumLineBytes];long low=0,high=selected.Length/8;
        while(low<high){var mid=low+(high-low)/2;selected.Position=mid*8;selected.ReadExactly(pointer);if(BinaryPrimitives.ReadInt64LittleEndian(pointer)<from-1)low=mid+1;else high=mid;}
        selected.Position=low*8;
        while(selected.Position<selected.Length)
        {
            token.ThrowIfCancellationRequested();selected.ReadExactly(pointer);var row=BinaryPrimitives.ReadInt64LittleEndian(pointer);if(row>=through)break;records.Position=row*32;records.ReadExactly(record);var length=BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(8));if(length is <=0 or >MaximumLineBytes)continue;source.Position=BinaryPrimitives.ReadInt64LittleEndian(record);source.ReadExactly(bytes.AsSpan(0,(int)length));var key=keys.Read(bytes.AsSpan(0,(int)length),row==0);if(key is { } value)await index.MarkSucceededAsync(value,row+1,token);
        }
    }
    public FileSimulationRequest ResumeOptions(string owner,string id)
    {
        var job=Find(owner,id);lock(sync)
        {
            if(job.View.ResumeVersion!=1||job.RunOptions is null||job.View.State is not ("Cancelled" or "Interrupted"))throw new InvalidOperationException("只有保存了断点的未完成任务可以继续；已完成/旧历史不可重新校验。");
            return job.RunOptions;
        }
    }
    public async Task<DataFileView> ResumeSimulationAsync(string owner,string id,FileSimulationRequest? options=null,IReadOnlyList<ProxyPoolNode>? proxyNodes=null,Func<CancellationToken,Task<IReadOnlyList<ProxyPoolNode>>>? refill=null)
    {
        var job=Find(owner,id);var saved=ResumeOptions(owner,id);if(job.Runner is { } previous)await previous;
        options??=saved;VerifySource(job);
        if(options.UseProxyFlow&&(proxyNodes is null||proxyNodes.Count==0))throw new InvalidOperationException("继续前需要重新提取未过期代理。");
        if(exportGate.CurrentCount==0||!scanGate.Wait(0))throw new InvalidOperationException("其他任务或导出正在运行。");
        try
        {
            var rows=job.View.RowsCommitted;var offset=job.View.BytesRead;
            if(rows==0){if(offset!=0)throw new InvalidDataException("断点不一致，未从头启动。");}
            else{using var input=File.OpenRead(Path.Combine(job.Folder,"rows.bin"));input.Position=checked((rows-1)*32);var record=new byte[32];input.ReadExactly(record);if(BinaryPrimitives.ReadInt64LittleEndian(record)+BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(16))!=offset||offset>job.View.TotalBytes)throw new InvalidDataException("断点不一致，未从头启动。");}
            void Trim(string name,long length){using var stream=new FileStream(Path.Combine(job.Folder,name),FileMode.OpenOrCreate,FileAccess.Write,FileShare.Read);if(stream.Length<length)throw new InvalidDataException("断点索引缺失。");stream.SetLength(length);}
            Trim("rows.bin",checked(rows*32));foreach(var category in Categories)Trim(category+".idx",checked(job.View.Counts.GetValueOrDefault(category)*8));
            if(job.View.UseDevicePool)Trim("devices.idx",checked(rows*12));if(job.View.VerificationEvidenceVersion>0)Trim("evidence.idx",checked(rows*8));
            if(options.DebugMode)RepairTrace(job.Folder);
            job.LivePool=null;job.ProxyNodes=proxyNodes?.Select(x=>x with{}).ToList()??[];
            if(options.UseProxyFlow)
            {
                var target=Math.Min(8192,Math.Max(options.Concurrency,proxyNodes!.Count));var selected=proxyNodes.Take(target).ToArray();var ids=history.RegisterProxies(owner,id,selected);job.LivePool=new(target,options.ProxyTtlSeconds);job.LivePool.Merge(selected.Select((x,i)=>new LiveProxyEntry(x.Address,ids[i])).ToArray(),job.LivePool.Timestamp-(long)(Math.Max(0,options.InitialProxyAgeMs)/1000d*TimeProvider.System.TimestampFrequency));
            }
            job.Devices=options.UseDevicePool?DevicePoolFor(owner,options.Concurrency,options.DeviceCooldownSeconds):null;job.DeviceBaseline=job.Devices?.Snapshot();job.DeviceUses=job.View.DeviceUsesStarted;job.RunOptions=options;job.Refill=refill;job.PauseSignal=null;job.Cancellation?.Dispose();job.Cancellation=CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            lock(sync){job.View=job.View with{State="Running",Paused=false,Error="",ResumeCount=job.View.ResumeCount+1,ResumeStartByte=offset,ResumeStartRow=rows+1,RowsRead=rows,InFlight=0,CurrentRowsPerSecond=0};Save(job);Store(Path.Combine(OwnerRoot(owner),"current.json"),id);}
            job.Runner=Task.Run(()=>SimulateAsync(job,options,true));return job.View;
        }
        catch{scanGate.Release();throw;}
    }
    private static void RepairTrace(string folder)
    {
        using var index=new FileStream(Path.Combine(folder,"attempts.idx"),FileMode.OpenOrCreate,FileAccess.ReadWrite);using var data=new FileStream(Path.Combine(folder,"attempts.jsonl"),FileMode.OpenOrCreate,FileAccess.ReadWrite);var count=index.Length/8;var pointer=new byte[8];var bytes=new byte[4096];long end=0;
        while(count>0)
        {
            index.Position=(count-1)*8;index.ReadExactly(pointer);var start=BinaryPrimitives.ReadInt64LittleEndian(pointer);if(start>=0&&start<data.Length){data.Position=start;var n=0;while(n<bytes.Length){var b=data.ReadByte();if(b<0)break;if(b==10){try{JsonSerializer.Deserialize<ProxyAttemptTrace>(bytes.AsSpan(0,n),new JsonSerializerOptions(JsonSerializerDefaults.Web));end=data.Position;}catch(JsonException){}break;}bytes[n++]=(byte)b;}if(end>0)break;}count--;
        }
        index.SetLength(count*8);data.SetLength(end);
    }
}
