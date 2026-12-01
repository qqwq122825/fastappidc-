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
    public FileExportView StartExport(string owner, string fileId, string category,string format="original")
    {
        if(format is not ("original" or "accountPassword"))throw new ArgumentException("Unknown export format.");
        Category(category); var source = Find(owner, fileId); VerifySource(source); var file = Get(owner, fileId);
        if (file.State == "Running" || !exportGate.Wait(0)) throw new InvalidOperationException("Another export is running.");
        try
        {
            var id = Guid.NewGuid().ToString("N"); var folder = ExportFolder(owner, id); Directory.CreateDirectory(folder);
            var view = new FileExportView { Id = id, FileId = fileId,Format=format, Name = format=="accountPassword"?category+"-账号密码-"+Path.GetFileNameWithoutExtension(file.Name)+".txt":category + "-" + file.Name, Category = category, State = "Running",
                TotalRows = category == "all" ? file.RowsCommitted : file.Counts.GetValueOrDefault(category), ExpectedBytes = format=="original"&&file.State == "Completed" && category == "all" ? file.TotalBytes : 0 };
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
                Action<long,long> progress=(written, rows) =>
                {
                    if (clock.ElapsedMilliseconds - last < 500) return;
                    Publish(written, rows);
                    if (new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace < 1024L * 1024 * 1024) throw new IOException("Export disk low-water stop.");
                };
                bytes = initial.Format=="accountPassword"
                    ?await ExportAccountPasswordAsync(owner,initial.FileId,initial.Category,target,token,progress)
                    :await ExportAsync(owner,initial.FileId,initial.Category,target,token,progress);
                await file.FlushAsync(token); file.Flush(true);
            }
            token.ThrowIfCancellationRequested(); File.Move(part, Path.Combine(folder, "result.txt"));
            Publish(bytes, initial.TotalRows, "Completed", sha: Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
        }
        catch (Exception error)
        {
            try { Publish(view.BytesWritten, view.RowsWritten, token.IsCancellationRequested ? "Cancelled" : "Failed", token.IsCancellationRequested ? "导出已取消；未发布.partial。" : error is FormatException?error.Message:"导出失败：" + error.GetType().Name); } catch { }
        }
        finally { if (!gateReleased) exportGate.Release(); }
    }
    // Bounded per-line conversion, never export rendered/truncated grid cells.
    // No headers/status/proxy columns, no password trimming, UTF8(no BOM)+CRLF.
    private async Task<long> ExportAccountPasswordAsync(string owner,string id,string category,Stream output,CancellationToken token,Action<long,long> progress)
    {
        var job=Find(owner,id);var view=Get(owner,id);VerifySource(job);
        var total=category=="all"?view.RowsCommitted:view.Counts.GetValueOrDefault(category);var clock=Stopwatch.StartNew();
        using var records=new FileStream(Path.Combine(job.Folder,"rows.bin"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite,65536);
        using var index=category=="all"||total==0?null:new FileStream(Path.Combine(job.Folder,category+".idx"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite,65536);
        using var source=new FileStream(job.SourcePath,FileMode.Open,FileAccess.Read,FileShare.Read,65536);
        var record=new byte[32];var rowIndex=new byte[8];var line=new byte[MaximumLineBytes];var strict=new System.Text.UTF8Encoding(false,true);var delimiterBytes="----"u8.ToArray();var newlineBytes="\r\n"u8.ToArray();long written=0;
        for(long selected=0;selected<total;selected++)
        {
            token.ThrowIfCancellationRequested();long row=selected;if(index is not null){index.ReadExactly(rowIndex);row=System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(rowIndex);}
            records.Position=checked(row*32);records.ReadExactly(record);var offset=System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(record);var length=System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(8));
            if(length is <=0 or >MaximumLineBytes)throw new FormatException($"第{row+1}行不是有效账号密码，未发布TXT；请检查原文件/筛选分类。");
            source.Position=offset;source.ReadExactly(line.AsSpan(0,(int)length));var skip=row==0&&length>=3&&line[0]==239&&line[1]==187&&line[2]==191?3:0;
            try{strict.GetCharCount(line,skip,(int)length-skip);}catch(System.Text.DecoderFallbackException){throw new FormatException($"第{row+1}行不是有效UTF-8，未发布TXT。");}
            if(!AccountPasswordFormat.TrySplit(line.AsSpan(skip,(int)length-skip),out var separator,out var delimiter))throw new FormatException($"第{row+1}行缺少有效账号---密码，未发布TXT；请检查原文件/筛选分类。");
            await output.WriteAsync(line.AsMemory(skip,separator),token);await output.WriteAsync(delimiterBytes,token);var passwordAt=skip+separator+delimiter;await output.WriteAsync(line.AsMemory(passwordAt,(int)length-passwordAt),token);await output.WriteAsync(newlineBytes,token);
            written+=(int)length-skip-delimiter+6;progress(written,selected+1);
        }
        lock(sync){job.View=job.View with{LastExportBytes=written,LastExportRows=total,LastExportCategory=category,LastExportMs=clock.Elapsed.TotalMilliseconds};Save(job);}
        return written;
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
