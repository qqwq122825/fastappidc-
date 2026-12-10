using Node.Contracts;
using Node.Contracts.Ui;
using Node.Engine;

namespace Node.Real.Facade;

public sealed class LocalTaskService(DataFileWorkspace workspace) : ILocalTaskService
{
    private static string Key(Guid owner) => owner.ToString("N");
    private static string Category(string? value) => string.IsNullOrEmpty(value) || value == "0" ? "all" : value;
    // Scheduling belongs to the service, never to either UI adapter. No synchronous
    // SQLite, filesystem or checkpoint wait runs on the caller's UI context.
    private static Task<T> Background<T>(Func<T> action, CancellationToken token) => Task.Run(action, token);
    public Task<DataFilePage> RowsAsync(Guid owner, Guid id, LocalRowsRequest request, CancellationToken token = default)
        => Background(() => workspace.PageCommitted(Key(owner), id.ToString("N"), Category(request.Category),
            Math.Max(1, request.Page), Math.Clamp(request.Size, 1, 100), request.Query, request.Preview), token);
    public Task<FileExportView> StartExportAsync(Guid owner, Guid id, LocalExportRequest request, CancellationToken token = default)
        => Background(() => workspace.StartExport(Key(owner), id.ToString("N"), Category(request.Category),
            string.IsNullOrEmpty(request.Format) ? "accountPasswordBundle" : request.Format), token);
    public Task<FileExportView> ExportAsync(Guid owner, string id, CancellationToken token = default)
        => Background(() => workspace.GetExport(Key(owner), id), token);
    public Task<FileExportView> CancelExportAsync(Guid owner, string id, CancellationToken token = default)
        => Background(() => workspace.CancelExport(Key(owner), id), token);
    public Task<LocalExportDownload> DownloadAsync(Guid owner, string id, CancellationToken token = default)
        => Background(() => {
            var view = workspace.GetExport(Key(owner), id);
            var path = workspace.ExportDownloadPath(Key(owner), id);
            if (!File.Exists(path)) throw new FileNotFoundException("导出文件不存在。");
            return new LocalExportDownload(path, view.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                ? "application/zip" : "text/plain; charset=utf-8", view.Name);
        }, token);
    public async Task ClearAsync(CancellationToken token = default)
        => await Background(() => workspace.ClearData(), token).ConfigureAwait(false);
    public Task<TaskHistoryPage> HistoryAsync(Guid owner, CancellationToken token = default)
        => Background(() => workspace.History(Key(owner)), token);
}
