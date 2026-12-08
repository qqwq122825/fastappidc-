using Node.Contracts;
using Node.Engine.Verification;

namespace Node.Engine;

internal sealed record DeviceDisplay(string Id,string Model,string OsVersion);

/// <summary>In-process catalogue for the CURRENT task only.
/// v30 keeps no SQLite task history: proxy addresses and device display facts
/// live in memory for as long as the task exists, and disappear with the process.
/// Result rows stay in their streamed files, which is what paging/export read.</summary>
internal sealed class TaskCatalogue
{
    private readonly object sync=new();
    private readonly Dictionary<string,Entry> entries=new(StringComparer.Ordinal);
    private int nextProxyId,nextDeviceId;
    private sealed class Entry
    {
        public readonly Dictionary<int,string> Proxies=[];
        public readonly Dictionary<string,int> ProxyIds=new(StringComparer.Ordinal);
        public readonly Dictionary<int,DeviceDisplay> Devices=[];
        public readonly Dictionary<string,int> DeviceIds=new(StringComparer.Ordinal);
        public readonly Dictionary<int,int> DeviceUsed=[];
    }
    private Entry For(string owner,string taskId)
    {
        var key=owner+":"+taskId;
        if(!entries.TryGetValue(key,out var entry))entries[key]=entry=new();
        return entry;
    }
    public int[] RegisterProxies(string owner,string taskId,IReadOnlyList<ProxyPoolNode> nodes)
    {
        lock(sync)
        {
            var entry=For(owner,taskId);var result=new int[nodes.Count];
            for(var i=0;i<nodes.Count;i++)
            {
                var address=nodes[i].Address;
                if(!entry.ProxyIds.TryGetValue(address,out var id)){id=++nextProxyId;entry.ProxyIds[address]=id;entry.Proxies[id]=address;}
                result[i]=id;
            }
            return result;
        }
    }
    public Dictionary<int,string> ProxyAddresses(string owner,string taskId,IEnumerable<int> ids)
    {
        var wanted=ids.Where(id=>id>0).Distinct().ToArray();if(wanted.Length==0)return [];if(wanted.Length>500)throw new ArgumentException();
        lock(sync)
        {
            if(!entries.TryGetValue(owner+":"+taskId,out var entry))return [];
            var result=new Dictionary<int,string>();
            foreach(var id in wanted)if(entry.Proxies.TryGetValue(id,out var address))result[id]=address;
            return result;
        }
    }
    public int[] ApplyDeviceChanges(string owner,string taskId,IReadOnlyList<DeviceCatalogueChange> changes)
    {
        lock(sync)
        {
            var entry=For(owner,taskId);var result=new int[changes.Count];
            for(var i=0;i<changes.Count;i++)
            {
                var change=changes[i];
                if(change.Device is { } device)
                {
                    var key=device.Id;
                    if(!entry.DeviceIds.TryGetValue(key,out var id)){id=++nextDeviceId;entry.DeviceIds[key]=id;entry.Devices[id]=new(device.Id,device.Model,device.OsVersion);entry.DeviceUsed[id]=change.Used;}
                    else entry.DeviceUsed[id]=Math.Max(entry.DeviceUsed.GetValueOrDefault(id),change.Used);
                    result[i]=id;
                }
                else
                {
                    if(change.Id>0&&entry.DeviceUsed.ContainsKey(change.Id))entry.DeviceUsed[change.Id]=Math.Max(entry.DeviceUsed[change.Id],change.Used);
                    result[i]=change.Id;
                }
            }
            return result;
        }
    }
    public Dictionary<int,DeviceDisplay> DeviceDetails(string owner,string taskId,IEnumerable<int> ids)
    {
        var wanted=ids.Where(id=>id>0).Distinct().ToArray();if(wanted.Length==0)return [];if(wanted.Length>500)throw new ArgumentException();
        lock(sync)
        {
            if(!entries.TryGetValue(owner+":"+taskId,out var entry))return [];
            var result=new Dictionary<int,DeviceDisplay>();
            foreach(var id in wanted)if(entry.Devices.TryGetValue(id,out var device))result[id]=device;
            return result;
        }
    }
    public void Forget(string owner,string taskId){lock(sync)entries.Remove(owner+":"+taskId);}
    public void Clear(){lock(sync){entries.Clear();nextProxyId=nextDeviceId=0;}}
}
