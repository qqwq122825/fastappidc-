using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace SingleProcessPreview;

internal readonly record struct ReadTestProgress(bool Reading, int Rows, long Bytes);
internal readonly record struct ReadTestResult(int Rows, long Bytes, long WriteMs, long ReadMs)
{
    internal int BufferBytes { get; init; }
    internal bool WholeFile { get; init; }
    internal SyntheticLabels? Labels { get; init; }
}

// Only strict anonymous ordinal or demo/mock samples can be read. Demo/mock display labels
// are encoded as two numbers per accepted row. No arbitrary text or row callback is exposed.
internal static class SyntheticReadTest
{
    private const int RowBytes = 13; // UTF-8 without BOM, e.g. ROW-00000001 followed by LF
    private const int BlockRows = 4096;
    private const int ReportRows = 64 * BlockRows;
    private const int MiB = 1 << 20;

    // Both pressure estimates must allow the allocation. The GC's last sample is
    // only an estimate. Cap the optional buffer and preserve the existing fallback.
    internal static long Budget(long available, long threshold, long load, long processBytes)
    {
        if (available <= 0 || threshold <= 0 || load <= 0 || processBytes <= 0) return 0;
        long headroom = Math.Min(available - processBytes, threshold - load);
        if (headroom <= 256L * MiB) return 0;
        return Math.Min(384L * MiB, (headroom - 256L * MiB) / 6);
    }

    private static long CurrentBudget()
    {
        try
        {
            var gc = GC.GetGCMemoryInfo();
            using var process = Process.GetCurrentProcess();
            return Budget(gc.TotalAvailableMemoryBytes, gc.HighMemoryLoadThresholdBytes,
                gc.MemoryLoadBytes, Math.Max(process.PrivateMemorySize64, GC.GetTotalMemory(false)));
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { return 0; }
    }

    internal static ReadTestResult Run(int rows, IProgress<ReadTestProgress>? progress,
        CancellationToken token, bool autoBuffer = false) =>
        RunFixture(rows, progress, token, autoBuffer ? null : 0L);

    // Tests can supply a deterministic memory budget for this private fixture.
    internal static ReadTestResult RunFixture(int rows, IProgress<ReadTestProgress>? progress,
        CancellationToken token, long? budget)
    {
        if (rows is < 1 or > 10_000_000) throw new ArgumentOutOfRangeException(nameof(rows));
        token.ThrowIfCancellationRequested();
        var buffer = new byte[BlockRows * RowBytes]; // Always available as the small read buffer.
        string path = Path.Combine(PortableStorage.Current.TempPath, $"SinglePreview-{Guid.NewGuid():N}.txt");
        // CreateNew prevents replacement, and the OS removes this file on close
        // on success, cancellation, or exception. Never reopen any file by path.
        using var fixture = DebugTrace.Measure("file.fixture", rows);
        using var file = OpenFile(path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, FileOptions.SequentialScan | FileOptions.DeleteOnClose);

        var saved = WriteRows(file, rows, progress, token, buffer);
        return ReadRows(file, rows, progress, token, budget, buffer, saved.WriteMs);
    }

    internal static ReadTestResult SaveSample(string path, int rows, IProgress<ReadTestProgress>? progress,
        CancellationToken token)
    {
        if (rows is < 1 or > 10_000_000) throw new ArgumentOutOfRangeException(nameof(rows));
        token.ThrowIfCancellationRequested();
        string target = LocalTextPath(path, false);
        if (File.Exists(target) || Directory.Exists(target)) throw new IOException("目标已存在，请使用新文件名。");
        string partial = Path.Combine(Path.GetDirectoryName(target)!, $".Preview-{Guid.NewGuid():N}.tmp");
        bool owned = false;
        try
        {
            ReadTestResult result;
            using (var file = OpenFile(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                FileOptions.SequentialScan))
            {
                owned = true;
                result = WriteRows(file, rows, progress, token, new byte[BlockRows * RowBytes]);
            }
            token.ThrowIfCancellationRequested();
            // Commit by same-directory rename. A new file created at the destination
            // while we were writing is protected by the no-overwrite move.
            using (DebugTrace.Measure("file.rename")) File.Move(partial, target, overwrite: false);
            owned = false;
            return result;
        }
        finally
        {
            if (owned)
                using (DebugTrace.Measure("file.cleanup")) File.Delete(partial);
        }
    }

    internal static ReadTestResult CheckSample(string path, IProgress<ReadTestProgress>? progress,
        CancellationToken token, bool autoBuffer)
    {
        using var check = DebugTrace.Measure("file.check");
        try
        {
            token.ThrowIfCancellationRequested();
            string target = LocalTextPath(path, true);
            using var file = OpenFile(target, FileMode.Open, FileAccess.Read, FileShare.Read,
                FileOptions.SequentialScan);
            long bytes = file.Length;
            if (bytes < RowBytes || bytes > 384L * MiB)
                throw new InvalidDataException("请选择非空的合成样例 TXT，文件最大为 384 MiB。");
            // Reject unrelated files before considering any sizeable allocation.
            Span<byte> first = stackalloc byte[RowBytes];
            ReadBlock(file, first);
            bool ordinal = first.SequenceEqual("ROW-00000001\n"u8);
            bool demo = first.StartsWith("\uFEFF"u8) || first[0] is 10 or 13 or 32 or 9 or 68 or 100;
            first.Clear();
            if (ordinal && bytes <= 10_000_000L * RowBytes && bytes % RowBytes == 0)
                return ReadRows(file, (int)(bytes / RowBytes), progress, token,
                    autoBuffer ? null : 0L, new byte[BlockRows * RowBytes], 0);
            if (!demo) throw new InvalidDataException("仅支持连续序号样例或 demo001----mock001 格式的合成样例。");
            return CountDemoRows(file, (int)bytes, progress, token, autoBuffer);
        }
        catch (OperationCanceledException) { DebugTrace.Mark("file.cancelled"); throw; }
        catch { check.Fail(); throw; }
    }

    private static ReadTestResult CountDemoRows(FileStream file, int bytes, IProgress<ReadTestProgress>? progress,
        CancellationToken token, bool autoBuffer)
    {
        const int maxLine = 80;
        var watch = Stopwatch.StartNew();
        byte[] buffer = new byte[BlockRows * RowBytes];
        Span<byte> carry = stackalloc byte[maxLine + 1]; // optional CR before LF
        int used = 0, line = 1;
        var labels = new SyntheticLabels.Builder();
        try
        {
            file.Position = 0;
            bool whole = Prefetch(file, bytes, autoBuffer ? null : 0L, ref buffer, token);
            for (int offset = 0; offset < bytes;)
            {
                token.ThrowIfCancellationRequested();
                int size = Math.Min(BlockRows * RowBytes, bytes - offset);
                Span<byte> chunk = buffer.AsSpan(whole ? offset : 0, size);
                if (!whole) ReadBlock(file, chunk);
                using (var parse = DebugTrace.Measure("file.parse.pairs", size))
                {
                    try
                    {
                        if (offset == 0 && chunk.StartsWith("\uFEFF"u8)) chunk = chunk[3..];
                        while (!chunk.IsEmpty)
                        {
                            int end = chunk.IndexOf((byte)'\n');
                            int length = end < 0 ? chunk.Length : end;
                            if (length > carry.Length - used) throw BadDemoLine(line);
                            chunk[..length].CopyTo(carry[used..]);
                            used += length;
                            if (end < 0) break;
                            if (used > 0 && carry[used - 1] == (byte)'\r') used--;
                            CountDemoLine(carry[..used], line++, labels);
                            used = 0;
                            chunk = chunk[(end + 1)..];
                        }
                    }
                    catch { parse.Fail(); throw; }
                }
                int previous = offset;
                offset += size;
                if (offset < bytes && (previous == 0 || previous / (4 * MiB) != offset / (4 * MiB)))
                    progress?.Report(new ReadTestProgress(true, labels.Count, offset));
            }
            if (used > 0) CountDemoLine(carry[..used], line, labels);
            if (labels.Count == 0 || file.Position != bytes || file.ReadByte() != -1)
                throw new InvalidDataException("文件中没有可用的合成数据，或文件已发生变化。");
            token.ThrowIfCancellationRequested();
            progress?.Report(new ReadTestProgress(true, labels.Count, bytes));
            token.ThrowIfCancellationRequested();
            return new ReadTestResult(labels.Count, bytes, 0, watch.ElapsedMilliseconds)
                { BufferBytes = buffer.Length, WholeFile = whole, Labels = labels.Finish() };
        }
        finally
        {
            using (DebugTrace.Measure("file.clear.buffer", buffer.Length))
            {
                carry.Clear();
                buffer.AsSpan().Clear();
            }
        }
    }

    private static InvalidDataException BadDemoLine(int line) =>
        new($"第 {line} 行格式不符，须为 demo 加数字、四个短横线、mock 加数字。");

    private static void CountDemoLine(ReadOnlySpan<byte> input, int line, SyntheticLabels.Builder labels)
    {
        if (input.Length > 80) throw BadDemoLine(line);
        while (!input.IsEmpty && input[0] is 9 or 32) input = input[1..];
        while (!input.IsEmpty && input[^1] is 9 or 32) input = input[..^1];
        if (input.IsEmpty) return;
        // The only legal bytes are the two fixed ASCII labels, digits and the delimiter.
        // Both sides must be valid before the numerical labels are retained.
        int split = input.IndexOf("----"u8);
        if (split < 0 || !TryLabel(input[..split], "demo"u8, out uint account) ||
            !TryLabel(input[(split + 4)..], "mock"u8, out uint password))
            throw BadDemoLine(line);
        labels.Add(account, password);

        static bool TryLabel(ReadOnlySpan<byte> text, ReadOnlySpan<byte> lower, out uint value)
        {
            value = 1;
            if (text.Length is < 5 or > 12) return false;
            for (int i = 0; i < 4; i++) if ((text[i] | 32) != lower[i]) return false;
            for (int i = 4; i < text.Length; i++)
            {
                uint digit = (uint)(text[i] - '0');
                if (digit > 9) return false;
                value = value * 10 + digit;
            }
            return true;
        }
    }

    private static string LocalTextPath(string path, bool reading)
    {
        using var pathCheck = DebugTrace.Measure("file.check.path");
        const string message = "请选择本地磁盘上的普通 .txt 文件。";
        if (string.IsNullOrWhiteSpace(path) || path.Length < 4 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || (path[2] != '\\' && path[2] != '/') || path.AsSpan(2).Contains(':') ||
            !string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(message);
        // Windows can translate a DOS device name into a namespace path during
        // canonicalization. Check the original components before asking the OS
        // about either the drive or the file.
        foreach (var part in path[3..].Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            if (Reserved(part)) throw new InvalidDataException(message);

        string full;
        try { full = Path.GetFullPath(path); }
        catch (ArgumentException) { throw new InvalidDataException(message); }
        catch (NotSupportedException) { throw new InvalidDataException(message); }
        string? root = Path.GetPathRoot(full);
        if (root is not { Length: 3 } || !char.IsAsciiLetter(root[0]) ||
            root[1] != ':' || (root[2] != '\\' && root[2] != '/'))
            throw new InvalidDataException(message);
        var drive = new DriveInfo(root);
        if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            throw new InvalidDataException(message);

        // Do not follow junctions or links into a network share. Check DOS device
        // aliases before querying the final file, even with an apparent .txt suffix.
        if (Reserved(Path.GetFileName(full))) throw new InvalidDataException(message);
        var parents = new Stack<DirectoryInfo>();
        for (var parent = Directory.GetParent(full); parent != null; parent = parent.Parent)
            parents.Push(parent);
        foreach (var parent in parents)
        {
            if (Reserved(parent.Name) || (parent.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException(message);
        }
        if (reading && (File.GetAttributes(full) & (FileAttributes.Directory | FileAttributes.Device |
            FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
            throw new InvalidDataException(message);
        return full;

        static bool Reserved(string name)
        {
            string prefix = name.Split('.')[0].TrimEnd().ToUpperInvariant();
            return prefix is "CON" or "CONIN$" or "CONOUT$" or "PRN" or "AUX" or "NUL" or "CLOCK$" ||
                (prefix.Length == 4 && (prefix.StartsWith("COM", StringComparison.Ordinal) ||
                prefix.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(prefix[3]));
        }
    }

    private static FileStream OpenFile(string path, FileMode mode, FileAccess access, FileShare share, FileOptions options)
    {
        using var open = DebugTrace.Measure("file.open");
        try { return new FileStream(path, mode, access, share, 1, options); }
        catch { open.Fail(); throw; }
    }

    // All reads are measured at I/O-block boundaries, never per parsed record.
    private static void ReadBlock(FileStream file, Span<byte> destination)
    {
        using var read = DebugTrace.Measure("file.read.block", destination.Length);
        try { file.ReadExactly(destination); }
        catch { read.Fail(); throw; }
    }

    private static void Report(IProgress<ReadTestProgress>? progress, CancellationToken token,
        bool reading, int done, int rows)
    {
        if (done == BlockRows || done == rows || done % ReportRows == 0)
            progress?.Report(new ReadTestProgress(reading, done, (long)done * RowBytes));
        token.ThrowIfCancellationRequested();
    }

    private static ReadTestResult WriteRows(FileStream file, int rows, IProgress<ReadTestProgress>? progress,
        CancellationToken token, byte[] buffer)
    {
        long expectedBytes = (long)rows * RowBytes;
        var timer = Stopwatch.StartNew();
        for (int written = 0; written < rows;)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(BlockRows, rows - written);
            Span<byte> block = buffer.AsSpan(0, count * RowBytes);
            using (DebugTrace.Measure("file.generate.block", block.Length))
            {
                for (int i = 0; i < count; i++)
                {
                    Span<byte> row = block.Slice(i * RowBytes, RowBytes);
                    "ROW-"u8.CopyTo(row);
                    int n = written + i + 1;
                    for (int j = 11; j >= 4; j--)
                    {
                        row[j] = (byte)('0' + n % 10);
                        n /= 10;
                    }
                    row[12] = (byte)'\n';
                }
            }
            using (var write = DebugTrace.Measure("file.write.block", block.Length))
            {
                try { file.Write(block); }
                catch { write.Fail(); throw; }
            }
            written += count;
            Report(progress, token, false, written, rows);
        }
        using (var flush = DebugTrace.Measure("file.flush"))
        {
            try { file.Flush(flushToDisk: true); }
            catch { flush.Fail(); throw; }
        }
        long writeMs = timer.ElapsedMilliseconds;
        token.ThrowIfCancellationRequested();
        if (file.Position != expectedBytes || file.Length != expectedBytes)
            throw new InvalidDataException("合成文件写入字节数不符。");

        return new ReadTestResult(rows, expectedBytes, writeMs, 0) { BufferBytes = buffer.Length };
    }

    private static bool Prefetch(FileStream file, long expectedBytes, long? budget, ref byte[] buffer,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool wholeFile;
        using (DebugTrace.Measure("file.memory.budget")) wholeFile = expectedBytes <= (budget ?? CurrentBudget());
        if (wholeFile && expectedBytes > buffer.Length)
        {
            token.ThrowIfCancellationRequested();
            using var allocation = DebugTrace.Measure("file.prefetch.allocate", expectedBytes);
            try { buffer = GC.AllocateUninitializedArray<byte>((int)expectedBytes); }
            catch (OutOfMemoryException) { allocation.Fail(); wholeFile = false; }
        }
        if (wholeFile)
        {
            using var prefetch = DebugTrace.Measure("file.prefetch", expectedBytes);
            // Load every byte before validation. Limit each synchronous I/O to
            // one MiB to provide cancellation points even during the initial fill.
            for (int offset = 0; offset < expectedBytes; offset += MiB)
            {
                token.ThrowIfCancellationRequested();
                ReadBlock(file, buffer.AsSpan(offset, Math.Min(MiB, (int)expectedBytes - offset)));
            }
        }
        else DebugTrace.Mark("file.read.streaming");
        return wholeFile;
    }

    private static ReadTestResult ReadRows(FileStream file, int rows, IProgress<ReadTestProgress>? progress,
        CancellationToken token, long? budget, byte[] buffer, long writeMs)
    {
        long expectedBytes = (long)rows * RowBytes;
        // This immediate readback can use the OS file cache. The time includes
        // checking all eight digits, the prefix and the line ending on every row.
        file.Position = 0;
        var timer = Stopwatch.StartNew();
        bool wholeFile = Prefetch(file, expectedBytes, budget, ref buffer, token);
        int read = 0;
        while (read < rows)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(BlockRows, rows - read);
            Span<byte> block = buffer.AsSpan(wholeFile ? read * RowBytes : 0, count * RowBytes);
            if (!wholeFile) ReadBlock(file, block);
            using (var parse = DebugTrace.Measure("file.parse.ordinals", block.Length))
            {
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        ReadOnlySpan<byte> row = block.Slice(i * RowBytes, RowBytes);
                        if (!row[..4].SequenceEqual("ROW-"u8) || row[12] != (byte)'\n')
                            throw new InvalidDataException("合成文件行格式不符。");
                        int ordinal = 0;
                        for (int j = 4; j < 12; j++)
                        {
                            int digit = row[j] - '0';
                            if ((uint)digit > 9) throw new InvalidDataException("合成文件序号格式不符。");
                            ordinal = ordinal * 10 + digit;
                        }
                        if (ordinal != read + i + 1) throw new InvalidDataException("合成文件序号不连续。");
                    }
                }
                catch { parse.Fail(); throw; }
            }
            read += count;
            Report(progress, token, true, read, rows);
        }
        if (file.Position != expectedBytes || file.ReadByte() != -1)
            throw new InvalidDataException("合成文件回读字节数不符。");
        token.ThrowIfCancellationRequested();
        return new ReadTestResult(read, file.Position, writeMs, timer.ElapsedMilliseconds)
            { BufferBytes = buffer.Length, WholeFile = wholeFile };
    }
}
