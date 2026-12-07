using System.Text;

namespace SingleProcessPreview;

// Inbound admission only. Nothing written here comes from an unchecked input line.
// Only syntax-checked demonstration labels can be reconstructed into the app-owned file.
internal sealed class WebUploadFile : IDisposable
{
    internal const long MaxBytes = 384L * 1024 * 1024;
    private const int Block = 64 * 1024;
    internal string Path { get; }
    internal int Rows { get; private set; }
    private int disposed;

    private WebUploadFile(string path) => Path = path;

    internal static async Task<WebUploadFile> ReceiveAsync(Stream source, long size, CancellationToken token)
    {
        if (size is < 14 or > MaxBytes) throw new InvalidDataException();
        string filename = System.IO.Path.Combine(PortableStorage.Current.TempPath, $"SingleProcessPreview-web-{Guid.NewGuid():N}.txt");
        var result = new WebUploadFile(filename);
        var input = new byte[Block];
        var output = new byte[Block + 32];
        var carry = new byte[81]; // 80 input bytes plus optional CR before LF.
        bool created = false;
        try
        {
            using var span = DebugTrace.Measure("web.upload.check", size);
            try
            {
                await using (var dest = new FileStream(filename, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    created = true;
                    int n = 0, stored = 0;
                    for (long offset = 0; offset < size;)
                    {
                        token.ThrowIfCancellationRequested();
                        int length = (int)Math.Min(Block, size - offset);
                        await source.ReadExactlyAsync(input.AsMemory(0, length), token).ConfigureAwait(false);
                        int i = offset == 0 && input.AsSpan(0, length).StartsWith("\uFEFF"u8) ? 3 : 0;
                        while (i < length)
                        {
                            int lf = Array.IndexOf(input, (byte)10, i, length - i);
                            int part = (lf < 0 ? length : lf) - i;
                            if (part > carry.Length - n) throw new InvalidDataException();
                            input.AsSpan(i, part).CopyTo(carry.AsSpan(n));
                            n += part;
                            if (lf < 0) break;
                            if (n > 0 && carry[n - 1] == 13) n--;
                            stored += result.ConvertLine(carry.AsSpan(0, n), output.AsSpan(stored));
                            n = 0;
                            i = lf + 1;
                            if (stored >= Block)
                            {
                                await dest.WriteAsync(output.AsMemory(0, stored), token).ConfigureAwait(false);
                                stored = 0;
                            }
                        }
                        offset += length;
                    }
                    if (n > 0) stored += result.ConvertLine(carry.AsSpan(0, n), output.AsSpan(stored));
                    if (result.Rows == 0) throw new InvalidDataException();
                    if (stored > 0) await dest.WriteAsync(output.AsMemory(0, stored), token).ConfigureAwait(false);
                    await dest.FlushAsync(token).ConfigureAwait(false);
                }
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch { span.Fail(); throw; }
        }
        catch
        {
            if (created) result.Dispose();
            throw;
        }
        finally { Array.Clear(input); Array.Clear(output); Array.Clear(carry); }
    }

    private int ConvertLine(ReadOnlySpan<byte> line, Span<byte> to)
    {
        if (line.Length > 80) throw new InvalidDataException();
        while (!line.IsEmpty && line[0] is 9 or 32) line = line[1..];
        while (!line.IsEmpty && line[^1] is 9 or 32) line = line[..^1];
        if (line.IsEmpty) return 0;
        int sep = line.IndexOf("----"u8);
        if (sep < 0) throw new InvalidDataException();
        var left = line[..sep];
        var right = line[(sep + 4)..];
        if (Rows == 10_000_000 || !Matches(left, "demo"u8) || !Matches(right, "mock"u8))
            throw new InvalidDataException();

        int pos = 0;
        "demo"u8.CopyTo(to); pos += 4;
        left[4..].CopyTo(to[pos..]); pos += left.Length - 4;
        "----mock"u8.CopyTo(to[pos..]); pos += 8;
        right[4..].CopyTo(to[pos..]); pos += right.Length - 4;
        to[pos++] = 10;
        Rows++;
        return pos;
    }

    private static bool Matches(ReadOnlySpan<byte> value, ReadOnlySpan<byte> prefix)
    {
        if (value.Length < 5 || value.Length > 12) return false;
        for (int i = 0; i < 4; i++) if ((value[i] | 32) != prefix[i]) return false;
        for (int i = 4; i < value.Length; i++) if ((uint)(value[i] - (byte)'0') > 9) return false;
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { File.Delete(Path); }
        catch (IOException) { PreviewLog.App.Record(PreviewEvent.WebError); }
        catch (UnauthorizedAccessException) { PreviewLog.App.Record(PreviewEvent.WebError); }
    }
}
