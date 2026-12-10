namespace Node.Contracts.Ui;

// Typed local application boundary. Both transports use the same normalization,
// committed-prefix queries, export validation, cancellation and cleanup semantics.
public sealed record LocalRowsRequest(string Category = "all", int Page = 1, int Size = 100, string Query = "", bool Preview = false);
public sealed record LocalExportRequest(string Category = "all", string Format = "accountPasswordBundle");
public sealed record LocalExportDownload(string Path, string ContentType, string Name);
public interface ILocalTaskService
{
    Task<DataFilePage> RowsAsync(Guid owner, Guid id, LocalRowsRequest request, CancellationToken token = default);
    Task<FileExportView> StartExportAsync(Guid owner, Guid id, LocalExportRequest request, CancellationToken token = default);
    Task<FileExportView> ExportAsync(Guid owner, string id, CancellationToken token = default);
    Task<FileExportView> CancelExportAsync(Guid owner, string id, CancellationToken token = default);
    Task<LocalExportDownload> DownloadAsync(Guid owner, string id, CancellationToken token = default);
    Task ClearAsync(CancellationToken token = default);
    Task<TaskHistoryPage> HistoryAsync(Guid owner, CancellationToken token = default);
}
