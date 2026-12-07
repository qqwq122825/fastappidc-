using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace SingleProcessPreview;

internal readonly record struct ReadTestProgress(bool Reading, int Rows, long Bytes);
internal readonly record struct ReadTestResult(int Rows, long Bytes, long WriteMs, long ReadMs);

// A closed I/O benchmark. Only a private, newly created file is used. No path,
// record contents, or row callbacks are exposed to the rest of the program.
internal static class SyntheticReadTest
{
    private const int RowBytes = 13; // UTF-8 without BOM, e.g. ROW-00000001 followed by LF
    private const int BlockRows = 4096;
    private const int ReportRows = 64 * BlockRows;

    internal static ReadTestResult Run(int rows, IProgress<ReadTestProgress>? progress, CancellationToken token)
    {
        if (rows is < 1 or > 10_000_000) throw new ArgumentOutOfRangeException(nameof(rows));
        token.ThrowIfCancellationRequested();
        long expectedBytes = (long)rows * RowBytes;
        var buffer = new byte[BlockRows * RowBytes]; // 53,248 bytes even for 10 million rows
        string path = Path.Combine(Path.GetTempPath(), $"SinglePreview-{Guid.NewGuid():N}.txt");
        // CreateNew prevents replacement, and the OS removes this file on close
        // on success, cancellation, or exception. Never reopen any file by path.
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.SequentialScan | FileOptions.DeleteOnClose);

        void Report(bool reading, int done)
        {
            if (done == BlockRows || done == rows || done % ReportRows == 0)
                progress?.Report(new ReadTestProgress(reading, done, (long)done * RowBytes));
            token.ThrowIfCancellationRequested();
        }

        var timer = Stopwatch.StartNew();
        for (int written = 0; written < rows;)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(BlockRows, rows - written);
            Span<byte> block = buffer.AsSpan(0, count * RowBytes);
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
            file.Write(block);
            written += count;
            Report(false, written);
        }
        file.Flush(flushToDisk: true);
        long writeMs = timer.ElapsedMilliseconds;
        token.ThrowIfCancellationRequested();
        if (file.Position != expectedBytes || file.Length != expectedBytes)
            throw new InvalidDataException("合成文件写入字节数不符。");

        // This immediate readback can use the OS file cache. The time includes
        // checking all eight digits, the prefix and the line ending on every row.
        file.Position = 0;
        timer.Restart();
        int read = 0;
        while (read < rows)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(BlockRows, rows - read);
            Span<byte> block = buffer.AsSpan(0, count * RowBytes);
            file.ReadExactly(block);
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
            read += count;
            Report(true, read);
        }
        if (file.Position != expectedBytes || file.ReadByte() != -1)
            throw new InvalidDataException("合成文件回读字节数不符。");
        token.ThrowIfCancellationRequested();
        return new ReadTestResult(read, file.Position, writeMs, timer.ElapsedMilliseconds);
    }
}
