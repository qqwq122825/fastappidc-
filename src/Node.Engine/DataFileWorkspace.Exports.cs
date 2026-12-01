using System.Diagnostics;
using System.Security.Cryptography;
using Node.Contracts;

namespace Node.Engine;

public sealed partial class DataFileWorkspace
{
    private readonly SemaphoreSlim exportGate = new(1, 1);
    private readonly Dictionary<string, (FileExportView View, CancellationTokenSource Cancel)> exports = new();
    private string ExportFolder(string owner, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException();
        return Path.Combine(OwnerRoot(owner), "exports", id);
    }
    public FileExportView StartExport(string owner, string fileId, string category)
    {
        Category(category); var source = Find(owner, fileId); VerifySource(source); var file = Get(owner, fileId);
        if (file.State == "Running" || !exportGate.Wait(0)) throw new InvalidOperationException("Another export is running.");
        try
        {
            var id = Guid.NewGuid().ToString("N"); var folder = ExportFolder(owner, id); Directory.CreateDirectory(folder);
            var view = new FileExportView { Id = id, FileId = fileId, Name = category + "-" + file.Name, Category = category, State = "Running",
                TotalRows = category == "all" ? file.RowsCommitted : file.Counts.GetValueOrDefault(category), ExpectedBytes = file.State == "Completed" && category == "all" ? file.TotalBytes : 0 };
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            lock (sync) { exports[owner + ":" + id] = (view, cancel); Store(Path.Combine(folder, "export.json"), view); }
            _ = Task.Run(() => BuildExport(owner, view, cancel.Token)); return view;
        }
        catch { exportGate.Release(); throw; }
    }
    public FileExportView GetExport(string owner, string id)
    {
        lock (sync)
        {
            if (exports.TryGetValue(owner + ":" + id, out var found)) return found.View;
            var view = Load<FileExportView>(Path.Combine(ExportFolder(owner, id), "export.json"));
            return view.State == "Running" ? view with { State = "Interrupted", Error = "导出进程中断，请重新生成；.partial不作为完成文件。" } : view;
        }
    }
    public FileExportView CancelExport(string owner, string id)
    {
        lock (sync) { if (exports.TryGetValue(owner + ":" + id, out var found)) found.Cancel.Cancel(); }
        return GetExport(owner, id);
    }
    public string ExportDownloadPath(string owner, string id)
    {
        var view = GetExport(owner, id); if (view.State != "Completed") throw new InvalidOperationException();
        return Path.Combine(ExportFolder(owner, id), "result.txt");
    }
    private async Task BuildExport(string owner, FileExportView initial, CancellationToken token)
    {
        var clock = Stopwatch.StartNew(); var folder = ExportFolder(owner, initial.Id); var part = Path.Combine(folder, "result.partial");
        var last = 0L; var view = initial; var gateReleased = false;
        void Publish(long bytes, long rows, string state = "Running", string error = "", string sha = "")
        {
            view = view with { BytesWritten = bytes, RowsWritten = rows, State = state, Error = error, Sha256 = sha, ElapsedMs = clock.Elapsed.TotalMilliseconds,
                MiBPerSecond = clock.Elapsed.TotalSeconds > 0 ? bytes / 1048576d / clock.Elapsed.TotalSeconds : 0,
                Percent = state == "Completed" ? 100 : initial.ExpectedBytes > 0 ? bytes * 100d / initial.ExpectedBytes : initial.TotalRows > 0 ? rows * 100d / initial.TotalRows : 0 };
            lock (sync) { exports[owner + ":" + initial.Id] = (view, exports[owner + ":" + initial.Id].Cancel); Store(Path.Combine(folder, "export.json"), view); if (state != "Running") { exportGate.Release(); gateReleased = true; } }
            last = clock.ElapsedMilliseconds;
        }
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); long bytes;
            await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536, true))
            {
                using var target = new HashingOutput(file, hash);
                bytes = await ExportAsync(owner, initial.FileId, initial.Category, target, token, (written, rows) =>
                {
                    if (clock.ElapsedMilliseconds - last < 500) return;
                    Publish(written, rows);
                    if (new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace < 1024L * 1024 * 1024) throw new IOException("Export disk low-water stop.");
                });
                await file.FlushAsync(token); file.Flush(true);
            }
            token.ThrowIfCancellationRequested(); File.Move(part, Path.Combine(folder, "result.txt"));
            Publish(bytes, initial.TotalRows, "Completed", sha: Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
        }
        catch (Exception error)
        {
            try { Publish(view.BytesWritten, view.RowsWritten, token.IsCancellationRequested ? "Cancelled" : "Failed", token.IsCancellationRequested ? "导出已取消；未发布.partial。" : "导出失败：" + error.GetType().Name); } catch { }
        }
        finally { if (!gateReleased) exportGate.Release(); }
    }
    private sealed class HashingOutput(Stream inner, IncrementalHash hash) : Stream
    {
        public override bool CanRead => false; public override bool CanWrite => true; public override bool CanSeek => false;
        public override long Length => inner.Length; public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); hash.AppendData(buffer, offset, count); }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { await inner.WriteAsync(buffer, cancellationToken); hash.AppendData(buffer.Span); }
        public override void Flush() => inner.Flush(); public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException(); public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException(); public override void SetLength(long l) => throw new NotSupportedException();
    }
}
