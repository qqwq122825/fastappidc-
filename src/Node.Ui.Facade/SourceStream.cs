using System.Text;

namespace Node.Ui.Facade;

/// <summary>
/// 顺序流式读取源文件。不把整份文件或全部行读入内存：只在 1 MB 缓冲区内滑动，
/// 单行上限由 <see cref="TaskRun.MaximumLineBytes"/> 约束，因此支持多 GB 输入。
/// </summary>
internal sealed class SourceStream : IDisposable
{
    private const int BufferSize = 1 << 20;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly FileStream stream;
    private readonly byte[] buffer = new byte[BufferSize];
    private int filled;
    private int position;
    private long consumed;
    private long currentLine;
    private byte[] line = new byte[4096];
    private int lineLength;

    internal SourceStream(string path, long startLine)
    {
        stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize,
            FileOptions.SequentialScan);
        skipTo = startLine <= 1 ? 1 : startLine;
        currentLine = 1;
    }

    private readonly long skipTo;

    /// <summary>下一次 <see cref="TryRead"/> 将返回的行号（1 起）。</summary>
    internal long CurrentLine => currentLine;

    /// <summary>统计行数：只数换行符，末尾无换行也算一行。多 GB 输入为线性扫描。</summary>
    internal static long CountLines(string path, CancellationToken token)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize,
            FileOptions.SequentialScan);
        var block = new byte[BufferSize];
        long lines = 0;
        var sawAny = false;
        var endsWithNewline = true;
        int read;
        while ((read = file.Read(block, 0, block.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            sawAny = true;
            endsWithNewline = block[read - 1] == (byte)'\n';
            var span = block.AsSpan(0, read);
            while (span.Length > 0)
            {
                var index = span.IndexOf((byte)'\n');
                if (index < 0) break;
                lines++;
                span = span[(index + 1)..];
            }
        }
        token.ThrowIfCancellationRequested();
        // 与流式读取一致：末尾没有换行时最后一段也算一行；空文件为 0 行。
        if (!sawAny) return 0;
        return endsWithNewline ? lines : lines + 1;
    }

    /// <summary>读取起始行之前的内容，返回实际跳过的行数。</summary>
    internal long SkipToStart(CancellationToken token)
    {
        while (currentLine < skipTo)
        {
            token.ThrowIfCancellationRequested();
            if (!TryReadRaw(out _, out _, out _)) break;
        }
        return currentLine - 1;
    }

    internal bool TryRead(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return TryReadRaw(out _, out _, out _);
    }

    /// <summary>读取下一行并给出分类结果。</summary>
    internal bool TryReadNext(CancellationToken token, out SourceRow row)
    {
        token.ThrowIfCancellationRequested();
        if (!TryReadRaw(out var offset, out var length, out var span))
        {
            row = default;
            return false;
        }
        row = Classify(span, offset, length);
        return true;
    }

    private bool TryReadRaw(out long lineOffset, out long lineBytes, out ReadOnlySpan<byte> content)
    {
        lineOffset = consumed;
        lineLength = 0;
        var sawAny = false;
        while (true)
        {
            if (position >= filled)
            {
                filled = stream.Read(buffer, 0, buffer.Length);
                position = 0;
                if (filled <= 0)
                {
                    if (!sawAny) { lineBytes = 0; content = default; return false; }
                    break;
                }
            }
            var span = buffer.AsSpan(position, filled - position);
            var newline = span.IndexOf((byte)'\n');
            if (newline < 0)
            {
                Append(span);
                consumed += span.Length;
                position = filled;
                sawAny = true;
                continue;
            }
            Append(span[..newline]);
            consumed += newline + 1;
            position += newline + 1;
            sawAny = true;
            break;
        }
        if (lineLength > 0 && line[lineLength - 1] == (byte)'\r') lineLength--;
        lineBytes = Math.Max(1, consumed - lineOffset);
        currentLine++;
        content = line.AsSpan(0, lineLength);
        return true;
    }

    private void Append(ReadOnlySpan<byte> span)
    {
        if (span.Length == 0) return;
        var ceiling = (int)Math.Min(int.MaxValue, TaskRun.MaximumLineBytes + 4096);
        if (lineLength + span.Length > ceiling)
        {
            // 超长行只保留标记位，不复制剩余内容。
            lineLength = (int)TaskRun.MaximumLineBytes + 1;
            return;
        }
        if (lineLength + span.Length > line.Length)
        {
            var grown = Math.Min(Math.Max(line.Length * 2, lineLength + span.Length), ceiling);
            Array.Resize(ref line, grown);
        }
        span.CopyTo(line.AsSpan(lineLength));
        lineLength += span.Length;
    }

    private static SourceRow Classify(ReadOnlySpan<byte> span, long offset, long length)
    {
        if (span.Length == 0) return new SourceRow(SourceKind.Empty, "", "", offset, length);
        if (span.Length > TaskRun.MaximumLineBytes) return new SourceRow(SourceKind.TooLong, "", "", offset, length);
        string text;
        try { text = StrictUtf8.GetString(span); }
        catch (DecoderFallbackException) { return new SourceRow(SourceKind.InvalidUtf8, "", "", offset, length); }
        var split = text.IndexOf("----", StringComparison.Ordinal);
        if (split <= 0) return new SourceRow(SourceKind.Empty, "", "", offset, length);
        var account = text[..split];
        var password = text[(split + 4)..];
        if (account.Length == 0 || password.Length == 0) return new SourceRow(SourceKind.Empty, "", "", offset, length);
        return new SourceRow(SourceKind.Verify, account, password, offset, length);
    }

    public void Dispose() => stream.Dispose();
}
