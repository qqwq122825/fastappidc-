using System.Text;

namespace Node.Ui.Facade;

/// <summary>
/// 输入文本的编码归一。拖入时只探测表头，非 UTF-8 才转码到暂存目录，
/// 因此 GBK 等来源会被转成 UTF-8 后按同一套规则解析。行数在转码前后保持一致。
/// </summary>
public static class TextNormalization
{
    private const int ProbeBytes = 1 << 20;
    private const int StreamBuffer = 1 << 20;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    static TextNormalization() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public sealed record Result(string Path, string Label, bool Converted, long Bytes);

    private sealed record Candidate(Encoding Encoding, int Skip, string Label);

    /// <summary>探测并（必要时）转码。UTF-8 合法时原样返回，不复制大文件。</summary>
    public static Result Normalize(string input, string stagingDirectory, CancellationToken token)
    {
        var size = new FileInfo(input).Length;
        var probeLength = (int)Math.Min(ProbeBytes, size);
        var probe = new byte[probeLength];
        using (var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBuffer,
                   FileOptions.SequentialScan))
        {
            var read = 0;
            while (read < probeLength)
            {
                var got = source.Read(probe, read, probeLength - read);
                if (got <= 0) break;
                read += got;
            }
            if (read < probeLength) Array.Resize(ref probe, read);
        }

        var detected = Detect(probe, probe.Length == size);
        if (detected is null || detected.Label.StartsWith("UTF-8", StringComparison.Ordinal))
            return new Result(input, detected?.Label ?? "UTF-8", false, size);

        Directory.CreateDirectory(stagingDirectory);
        var output = Path.Combine(stagingDirectory, $"{Guid.NewGuid():N}.txt");
        long written;
        using (var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBuffer,
                   FileOptions.SequentialScan))
        using (var target = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, StreamBuffer,
                   FileOptions.SequentialScan))
        {
            if (detected.Skip > 0) source.Position = detected.Skip;
            using var reader = new StreamReader(source, detected.Encoding, false, StreamBuffer, true);
            using var writer = new StreamWriter(target, Utf8NoBom, StreamBuffer, true);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                token.ThrowIfCancellationRequested();
                writer.Write(line);
                writer.Write('\n');
            }
            writer.Flush();
            written = target.Length;
        }
        return new Result(output, detected.Label + " → UTF-8", true, written);
    }

    private static Candidate? Detect(byte[] probe, bool wholeFile)
    {
        if (probe.Length >= 3 && probe[0] == 0xEF && probe[1] == 0xBB && probe[2] == 0xBF)
            return new Candidate(Encoding.UTF8, 3, "UTF-8 BOM");
        if (probe.Length >= 2 && probe[0] == 0xFF && probe[1] == 0xFE)
            return new Candidate(Encoding.Unicode, 2, "UTF-16LE");
        if (probe.Length >= 2 && probe[0] == 0xFE && probe[1] == 0xFF)
            return new Candidate(Encoding.BigEndianUnicode, 2, "UTF-16BE");
        if (TryDecode(probe, StrictUtf8, wholeFile)) return new Candidate(Encoding.UTF8, 0, "UTF-8");

        Candidate[] fallbacks =
        [
            new(Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback), 0, "GB18030/GBK"),
            new(Encoding.GetEncoding(950, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback), 0, "Big5"),
            new(Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback), 0, "Windows-1252")
        ];
        foreach (var candidate in fallbacks)
            if (TryDecode(probe, candidate.Encoding, wholeFile)) return candidate;
        return null;
    }

    private static bool TryDecode(byte[] probe, Encoding encoding, bool wholeFile)
    {
        if (probe.Length == 0) return encoding.CodePage == 65001;
        // 探测块可能截断多字节字符；整文件读取时要求严格，否则去掉尾部最多 3 个字节再判。
        var length = probe.Length;
        var attempts = wholeFile ? 1 : 4;
        for (var trim = 0; trim < attempts; trim++)
        {
            var take = Math.Max(0, length - trim);
            try
            {
                encoding.GetString(probe, 0, take);
                return true;
            }
            catch (DecoderFallbackException) { }
        }
        return false;
    }
}
