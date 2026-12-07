using Node.Engine;
namespace Node.Host;
internal static class DevicePoolSnapshotEndpoints
{
    internal static void Map(WebApplication app,DevicePoolSnapshotCache snapshots)
        =>app.MapGet("/devices/pool",()=>Results.Json(snapshots.Read()));
}
