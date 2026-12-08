using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using Node.Contracts;

namespace Node.Engine;

public sealed partial class DataFileWorkspace
{
    private static readonly string[] ExportBusinessCategories = ["PasswordCorrect", "PasswordIncorrect", "NotActivated", "Locked", "TwoFactor", "NotExists", "Timeout", "Other"];
    private static string ExportCategoryName(string category)=>category switch
    {
        "all"=>"全部行","PasswordCorrect"=>"密码正确","PasswordIncorrect"=>"密码错误","NotActivated"=>"未激活",
        "Locked"=>"锁定","TwoFactor"=>"双重验证","NotExists"=>"不存在","Timeout"=>"超时","Other"=>"其他",_=>category
    };
    private static string ExportTime()=>DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd_HH-mm-ss",System.Globalization.CultureInfo.InvariantCulture);
    private static string AccountPasswordExportName(string category,long rows,string? time=null)
    {
        time??=ExportTime();
        return $"{time}_{ExportCategoryName(category)}({rows.ToString(System.Globalization.CultureInfo.InvariantCulture)})_账号密码.txt";
    }
    private static string[] BundleCategories(DataFileView file,string category="all")=>category=="all"?ExportBusinessCategories.Where(item=>file.Counts.GetValueOrDefault(item)>0).ToArray():file.Counts.GetValueOrDefault(category)>0?[category]:[];
    // v31: the operator can drop whole categories from an "all" bundle before the
    // ZIP is built (for example the NotExists bucket). Unknown names are rejected
    // instead of silently producing a package that differs from the request.
    internal static string[] NormalizeExcluded(IEnumerable<string>? excluded)
    {
        var result=new List<string>();
        foreach(var raw in excluded??[]) foreach(var part in (raw??"").Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            if(!ExportBusinessCategories.Contains(part,StringComparer.Ordinal))throw new ArgumentException("未知的导出分类："+part);
            if(!result.Contains(part,StringComparer.Ordinal))result.Add(part);
        }
        return [..result];
    }
    private static string[] EffectiveBundleCategories(DataFileView file,string category,string excluded)
    {
        // The exclusion list only applies to the "all" bundle; an explicit single
        // category is always exported as asked.
        if(category!="all")return BundleCategories(file,category);
        var skip=NormalizeExcluded([excluded]);
        var chosen=BundleCategories(file,category);
        var kept=chosen.Where(item=>!skip.Contains(item,StringComparer.Ordinal)).ToArray();
        if(chosen.Length>0&&kept.Length==0)throw new InvalidOperationException("已排除全部分类，没有可导出的内容；请至少保留一个分类。");
        return kept;
    }
    private readonly SemaphoreSlim exportGate = new(1, 1);
    private readonly Dictionary<string, (FileExportView View, CancellationTokenSource Cancel)> exports = new();
    private string ExportFolder(string owner, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException();
        return Path.Combine(OwnerRoot(owner), "exports", id);
    }
    public FileExportView StartExport(string owner,string fileId,string category,string format="original",IEnumerable<string>? excluded=null)
    {lock(maintenanceSync)return StartExportCore(owner,fileId,category,format,string.Join(',',NormalizeExcluded(excluded)));}
    private FileExportView StartExportCore(string owner,string fileId,string category,string format,string excluded="")
    {
        if(format is not ("original" or "accountPassword" or "accountPasswordBundle" or "details"))throw new ArgumentException("Unknown export format.");
        Category(category); var source = Find(owner, fileId); var file = Get(owner, fileId);if(file.SqliteResultsVersion==0||format=="original")VerifySource(source);if(format=="details"&&file.SqliteResultsVersion==0)throw new InvalidOperationException("旧历史没有结构化阶段字段；不伪造详情。");
        if (file.State == "Running" || !exportGate.Wait(0)) throw new InvalidOperationException("Another export is running.");
        try
        {
            // Reject an empty selection before creating any export directories.
            var bundleCategories=format=="accountPasswordBundle"?EffectiveBundleCategories(file,category,excluded):[];var exportTime=ExportTime();
            var id = Guid.NewGuid().ToString("N"); var folder = ExportFolder(owner, id); Directory.CreateDirectory(folder);
            // Single-category healthy exports remain TXT. Anomalies need a ZIP so
            // their explicit report travels with the usable credentials.
            var singleBundleRejected=bundleCategories.Length==1&&file.SqliteResultsVersion>0
                ?SqliteResultStore.BundleCredentialCounts(source.Folder,bundleCategories[0],CommittedLastLine(file),Math.Max(1,file.StartRow)).Rejected:0;
            var totalRows = format=="accountPasswordBundle"?bundleCategories.Sum(item=>file.Counts.GetValueOrDefault(item)):category=="all"?file.RowsCommitted:file.Counts.GetValueOrDefault(category);
            var name=format switch
            {
                "accountPassword"=>AccountPasswordExportName(category,totalRows,exportTime),
                "details"=>$"{exportTime}_{ExportCategoryName(category)}({totalRows})_业务详情.txt",
                "accountPasswordBundle" when bundleCategories.Length>1||singleBundleRejected>0=>$"{exportTime}_全部结果({totalRows.ToString(System.Globalization.CultureInfo.InvariantCulture)})_账号密码.zip",
                "accountPasswordBundle" when bundleCategories.Length==1=>AccountPasswordExportName(bundleCategories[0],totalRows,exportTime),
                "accountPasswordBundle"=>$"{exportTime}_全部结果(0)_账号密码.txt",
                _=>category+"-"+file.Name
            };
            var view = new FileExportView { Id = id, FileId = fileId,Format=format, Name = name, Category = category, Excluded = excluded, State = "Running",
                TotalRows = totalRows, ExpectedBytes = format=="original"&&file.State == "Completed" && category == "all" && file.StartRow<=1 ? file.TotalBytes : 0 };
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            lock(sync)exports[owner+":"+id]=(view,cancel);Store(Path.Combine(folder,"export.json"),view);
            _ = Task.Run(() => BuildExport(owner, view, cancel.Token)); return view;
        }
        catch { exportGate.Release(); throw; }
    }
    public FileExportView GetExport(string owner, string id)
    {
        lock(sync)if(exports.TryGetValue(owner+":"+id,out var found))return found.View;
        lock(maintenanceSync)
        {
            var view=Load<FileExportView>(Path.Combine(ExportFolder(owner,id),"export.json"));
            return view.State=="Running"?view with{State="Interrupted",Error="导出进程中断，请重新生成；.partial不作为完成文件。"}:view;
        }
    }
    public FileExportView CancelExport(string owner, string id)
    {
        CancellationTokenSource? cancel;lock(sync)cancel=exports.TryGetValue(owner+":"+id,out var found)?found.Cancel:null;cancel?.Cancel();
        return GetExport(owner, id);
    }
    public string ExportDownloadPath(string owner, string id)
    {
        var view = GetExport(owner, id); if (view.State != "Completed") throw new InvalidOperationException();
        Find(owner,view.FileId); // A deleted task cannot authorize orphaned cache downloads.
        return Path.Combine(ExportFolder(owner, id), view.Name.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)?"result.zip":"result.txt");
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
            Store(Path.Combine(folder,"export.json"),view);
            lock(sync)exports[owner+":"+initial.Id]=(view,exports[owner+":"+initial.Id].Cancel);
            if(state!="Running"){exportGate.Release();gateReleased=true;}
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
                if(initial.Format=="accountPasswordBundle")
                {
                    var fileView=Get(owner,initial.FileId);var categories=EffectiveBundleCategories(fileView,initial.Category,initial.Excluded);var rowsDone=0L;
                    if(initial.Name.EndsWith(".zip",StringComparison.OrdinalIgnoreCase))
                    {
                        var rejectedPath=Path.Combine(folder,"rejected.partial");
                        try
                        {
                            await using var rejected=new FileStream(rejectedPath,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,true);
                            await rejected.WriteAsync(System.Text.Encoding.UTF8.GetBytes("行号\t分类\t已保存账号\t已保存密码\t说明\r\n"),token);
                            long rejectedRows=0,credentialRows=0;
                            using(var archive=new ZipArchive(target,ZipArchiveMode.Create,true))
                            {
                                var exportTime=initial.Name[..19];var job=Find(owner,initial.FileId);var maximumLine=CommittedLastLine(fileView);
                                foreach(var category in categories)
                                {
                                    token.ThrowIfCancellationRequested();var categoryRows=fileView.Counts.GetValueOrDefault(category);
                                    var stats=fileView.SqliteResultsVersion>0?SqliteResultStore.BundleCredentialCounts(job.Folder,category,maximumLine,Math.Max(1,fileView.StartRow)):(categoryRows,0L);
                                    var entry=archive.CreateEntry(AccountPasswordExportName(category,stats.Item1,exportTime),CompressionLevel.Optimal);
                                    await using(var entryStream=entry.Open())
                                    {
                                        if(fileView.SqliteResultsVersion>0)await SqliteResultStore.ExportBundleCredentials(job.Folder,category,entryStream,rejected,token,(_,rows)=>progress(file.Position,rowsDone+rows),maximumLine,Math.Max(1,fileView.StartRow));
                                        else await ExportAccountPasswordAsync(owner,initial.FileId,category,entryStream,token,(_,rows)=>progress(file.Position,rowsDone+rows));
                                    }
                                    credentialRows+=stats.Item1;rejectedRows+=stats.Item2;rowsDone+=stats.Item1+stats.Item2;progress(file.Position,rowsDone);
                                }
                                if(rejectedRows>0)
                                {
                                    await rejected.FlushAsync(token);rejected.Position=0;
                                    var report=archive.CreateEntry("异常行清单.txt",CompressionLevel.Optimal);
                                    await using(var output=report.Open())await rejected.CopyToAsync(output,token);

                                }
                            }
                            view=view with{RejectedRows=rejectedRows};
                        }
                        finally{if(File.Exists(rejectedPath))File.Delete(rejectedPath);}
                        bytes=file.Length;
                    }
                    else if(categories.Length==1)bytes=await ExportAccountPasswordAsync(owner,initial.FileId,categories[0],target,token,progress);
                    else bytes=0;
                }
                else if(initial.Format=="details"){var saved=Get(owner,initial.FileId);bytes=await SqliteResultStore.Export(Find(owner,initial.FileId).Folder,initial.Category,target,true,token,progress,CommittedLastLine(saved),Math.Max(1,saved.StartRow));}
                else bytes = initial.Format=="accountPassword"
                    ?await ExportAccountPasswordAsync(owner,initial.FileId,initial.Category,target,token,progress)
                    :await ExportAsync(owner,initial.FileId,initial.Category,target,token,progress);
                await file.FlushAsync(token); file.Flush(true);
            }
            token.ThrowIfCancellationRequested(); File.Move(part, Path.Combine(folder, initial.Name.EndsWith(".zip",StringComparison.OrdinalIgnoreCase)?"result.zip":"result.txt"));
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
        var job=Find(owner,id);var view=Get(owner,id);if(view.SqliteResultsVersion>0)return await SqliteResultStore.Export(job.Folder,category,output,false,token,progress,CommittedLastLine(view),Math.Max(1,view.StartRow));VerifySource(job);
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
        lock(sync)job.View=job.View with{LastExportBytes=written,LastExportRows=total,LastExportCategory=category,LastExportMs=clock.Elapsed.TotalMilliseconds};Save(job);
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
