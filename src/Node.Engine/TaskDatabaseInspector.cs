using System.Text.Json;
using Node.Contracts;

namespace Node.Engine;

/// <summary>Read-only command-line view of the task databases under data\tasks.
/// v30 keeps writing results.sqlite for every task; this inspector lets an
/// operator list and export those databases without any in-app history UI.</summary>
public sealed record TaskDatabaseSummary(string Folder,string Id,string Name,string State,string CreatedUtc,long DatabaseRows,long Committed,string SourcePath,bool SourceAvailable);

public static class TaskDatabaseInspector
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web){PropertyNameCaseInsensitive=true};
    public static IReadOnlyList<TaskDatabaseSummary> List(string dataRoot)
    {
        var tasks=Path.Combine(Path.GetFullPath(dataRoot),"tasks");
        if(!Directory.Exists(tasks))return [];
        var result=new List<TaskDatabaseSummary>();
        foreach(var folder in Directory.EnumerateDirectories(tasks,"*",SearchOption.AllDirectories))
        {
            var manifest=Path.Combine(folder,"job.json");var database=Path.Combine(folder,"results.sqlite");
            if(!File.Exists(manifest)||!File.Exists(database))continue;
            try
            {
                using var document=JsonDocument.Parse(File.ReadAllText(manifest));
                if(!document.RootElement.TryGetProperty("view",out var raw))continue;
                var view=raw.Deserialize<DataFileView>(Json);if(view is null)continue;
                long rows;try{rows=SqliteResultStore.Count(folder);}catch(Microsoft.Data.Sqlite.SqliteException){rows=-1;}
                var source=document.RootElement.TryGetProperty("sourcePath",out var value)?value.GetString()??"":"";
                result.Add(new(folder,view.Id,view.Name,view.State,view.CreatedUtc,rows,view.RowsCommitted,source,source.Length>0&&File.Exists(source)));
            }
            catch(Exception error)when(error is IOException or JsonException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException or ArgumentException){}
        }
        return result.OrderByDescending(item=>item.CreatedUtc,StringComparer.Ordinal).ToArray();
    }
}
