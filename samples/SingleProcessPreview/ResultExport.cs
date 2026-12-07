using System.IO.Compression;
using System.Text;

namespace SingleProcessPreview;

// Only exports validated synthetic labels, or deterministic demo/mock labels for an
// ordinal-only fixture. Never opens an input TXT or discovers a database by scanning.
internal static class ResultExport
{
    private static readonly string[] Names =
        ["全部模拟结果.zip", "密码正确.txt", "密码错误.txt", "未激活.txt", "锁定.txt", "双重验证.txt", "不存在.txt", "超时.txt", "其他.txt"];
    private const int Buffer = 64 * 1024;

    internal static string FileName(int category) => (uint)category < (uint)Names.Length
        ? Names[category] : throw new ArgumentOutOfRangeException(nameof(category));

    // Synchronous disk operation for a background worker. The optional progress observer
    // receives scanned row counts at 4,096-row boundaries, independent of the filter.
    internal static int Write(string databasePath, SyntheticLabels? labels, int category, string destination,
        CancellationToken token, IProgress<int>? scanned = null)
    {
        _ = FileName(category);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        token.ThrowIfCancellationRequested();
        string target = Path.GetFullPath(destination);
        if (Path.GetDirectoryName(target) is not string parent || File.Exists(target) || Directory.Exists(target))
            throw new IOException("目标已存在或无效，请使用新的导出文件名。");
        string partial = Path.Combine(parent, $".preview-export-{Guid.NewGuid():N}.tmp");
        bool owned = false;
        using var span = DebugTrace.Measure("export.write");
        try
        {
            int count;
            using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                Buffer, FileOptions.SequentialScan))
            {
                owned = true;
                if (category == 0) count = WriteZip(databasePath, labels, parent, output, token, scanned);
                else
                {
                    // One reusable line buffer per export. Maximum line size is 29 bytes.
                    byte[] line = new byte[29];
                    count = SimulationStore.VisitExportRows(databasePath, labels?.Count, category, (row, _) =>
                    {
                        int size = SyntheticLabels.WritePair(labels, row, line);
                        output.Write(line, 0, size);
                    }, token, scanned);
                }
                token.ThrowIfCancellationRequested();
                using (DebugTrace.Measure("export.flush")) output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(partial, target, overwrite: false);
            owned = false;
            return count;
        }
        catch (OperationCanceledException) { DebugTrace.Mark("export.cancelled"); throw; }
        catch { span.Fail(); throw; }
        finally { if (owned) File.Delete(partial); }
    }

    private static int WriteZip(string databasePath, SyntheticLabels? labels, string parent, Stream output,
        CancellationToken token, IProgress<int>? scanned)
    {
        // ZIP creation permits one open member at a time. Spool to eight bounded-buffer
        // streams in one read of the DB, then compress each stream. No category-sized RAM.
        FileStream?[] files = new FileStream?[8];
        try
        {
            for (int i = 0; i < files.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                files[i] = new FileStream(Path.Combine(parent, $".preview-group-{Guid.NewGuid():N}.tmp"),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, Buffer,
                    FileOptions.SequentialScan | FileOptions.DeleteOnClose);
            }
            byte[] line = new byte[29];
            int count = SimulationStore.VisitExportRows(databasePath, labels?.Count, 0, (row, group) =>
            {
                int size = SyntheticLabels.WritePair(labels, row, line);
                files[group - 1]!.Write(line, 0, size);
            }, token, scanned);

            using var phase = DebugTrace.Measure("export.zip", count);
            using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Encoding.UTF8);
            byte[] block = new byte[Buffer];
            for (int i = 0; i < files.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var file = files[i]!;
                file.Position = 0; // FileStream flushes its buffered writes before seeking.
                using var member = zip.CreateEntry(Names[i + 1], CompressionLevel.Fastest).Open();
                for (;;)
                {
                    token.ThrowIfCancellationRequested();
                    int n = file.Read(block);
                    if (n == 0) break;
                    member.Write(block, 0, n);
                }
            }
            return count;
        }
        finally
        {
            // Even a failing close (e.g. a full disk) must not skip the other handles.
            Exception? first = null;
            foreach (var file in files)
            {
                try { file?.Dispose(); }
                catch (Exception ex) { first ??= ex; }
            }
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    }
}
