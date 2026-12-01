using Node.Engine.Verification;
namespace Node.Engine;
internal sealed record DeviceDisplay(string Id,string Model,string OsVersion);
internal sealed partial class TaskHistoryStore
{
    public int[] ApplyDeviceChanges(string owner,string taskId,IReadOnlyList<DeviceCatalogueChange> changes)
    {
        lock(sync)
        {
            using var db=Open();using var tx=db.BeginTransaction();using var insert=db.CreateCommand();insert.Transaction=tx;
            insert.CommandText="INSERT INTO device_entries(owner,task_id,device_id,created_utc,used,max_uses,model,os_version) VALUES($owner,$task,$device,$created,$used,$limit,$model,$os) ON CONFLICT(owner,task_id,device_id) DO UPDATE SET used=max(used,excluded.used),max_uses=excluded.max_uses,model=excluded.model,os_version=excluded.os_version RETURNING id;";
            insert.Parameters.AddWithValue("$owner",owner);insert.Parameters.AddWithValue("$task",taskId);var device=insert.Parameters.AddWithValue("$device","");var created=insert.Parameters.AddWithValue("$created","");var used=insert.Parameters.AddWithValue("$used",0);var limit=insert.Parameters.AddWithValue("$limit",0);var model=insert.Parameters.AddWithValue("$model","");var os=insert.Parameters.AddWithValue("$os","");insert.Prepare();
            using var update=db.CreateCommand();update.Transaction=tx;update.CommandText="UPDATE device_entries SET used=max(used,$used) WHERE owner=$owner AND task_id=$task AND id=$id";update.Parameters.AddWithValue("$owner",owner);update.Parameters.AddWithValue("$task",taskId);var finalUsed=update.Parameters.AddWithValue("$used",0);var id=update.Parameters.AddWithValue("$id",0);update.Prepare();var result=new int[changes.Count];
            for(var i=0;i<changes.Count;i++)
            {
                var change=changes[i];if(change.Device is { } value){device.Value=value.Id;created.Value=value.CreatedUtc.ToString("O");used.Value=change.Used;limit.Value=change.Limit;model.Value=value.Model;os.Value=value.OsVersion;result[i]=checked((int)(long)insert.ExecuteScalar()!);}
                else{finalUsed.Value=change.Used;id.Value=change.Id;update.ExecuteNonQuery();}
            }
            tx.Commit();return result;
        }
    }
    public Dictionary<int,string> DeviceIds(string owner,string taskId,IEnumerable<int> ids)
        =>DeviceDetails(owner,taskId,ids).ToDictionary(item=>item.Key,item=>item.Value.Id);
    public Dictionary<int,DeviceDisplay> DeviceDetails(string owner,string taskId,IEnumerable<int> ids)
    {
        var wanted=ids.Where(id=>id>0).Distinct().ToArray();if(wanted.Length==0)return [];if(wanted.Length>500)throw new ArgumentException();
        lock(sync){using var db=Open();using var cmd=db.CreateCommand();cmd.Parameters.AddWithValue("$owner",owner);cmd.Parameters.AddWithValue("$task",taskId);var names=wanted.Select((id,i)=>{var name="$id"+i;cmd.Parameters.AddWithValue(name,id);return name;});cmd.CommandText="SELECT id,device_id,model,os_version FROM device_entries WHERE owner=$owner AND task_id=$task AND id IN ("+string.Join(',',names)+")";using var reader=cmd.ExecuteReader();var result=new Dictionary<int,DeviceDisplay>();while(reader.Read())result.Add(reader.GetInt32(0),new(reader.GetString(1),reader.GetString(2),reader.GetString(3)));return result;}
    }
}
