using System.Text;

namespace SingleProcessPreview;

// This simulation has no authenticator, no worker pool and no network dependency.
// Only the synthetic display label survives parsing. The second field is never stored.
internal sealed class DemoRow(string name)
{
    public string Name { get; } = name;
    public string Status { get; internal set; } = "等待中";
    public int DelaySeconds { get; internal set; }
}

internal sealed class LocalDemo
{
    private const int MaxBytes = 1_048_576;
    private const int MaxRows = 5_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly TimeProvider clock;
    private readonly List<(DemoRow Row, long Start)> visible = new(20);
    private int limit;
    private int next;

    private LocalDemo(List<DemoRow> rows, TimeProvider clock)
    {
        Rows = rows.AsReadOnly();
        this.clock = clock;
    }

    internal IReadOnlyList<DemoRow> Rows { get; }
    internal bool Running { get; private set; }
    internal bool Cancelled { get; private set; }
    internal int Completed => Correct + Incorrect;
    internal int Active => visible.Count;
    internal int Correct { get; private set; }
    internal int Incorrect { get; private set; }

    internal static Task<LocalDemo> LoadAsync(string path, CancellationToken token, TimeProvider? clock = null)
        => Task.Run(() =>
        {
            using var span = DebugTrace.Measure("local.parse");
            try { return Parse(path, token, clock ?? TimeProvider.System); }
            catch (OperationCanceledException) { DebugTrace.Mark("local.cancelled"); throw; }
            catch { span.Fail(); throw; }
        }, token);

    private static LocalDemo Parse(string path, CancellationToken token, TimeProvider clock)
    {
        token.ThrowIfCancellationRequested();
        if (!string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择演示 TXT 文件。");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > MaxBytes) throw new InvalidDataException("演示文件最大为 1 MiB。");
        using var reader = new StreamReader(input, StrictUtf8, detectEncodingFromByteOrderMarks: false);
        var rows = new List<DemoRow>();
        int lineNo = 0;
        try
        {
            while (reader.ReadLine() is { } line)
            {
                token.ThrowIfCancellationRequested();
                lineNo++;
                var text = line.AsSpan();
                if (lineNo == 1 && !text.IsEmpty && text[0] == '\uFEFF') text = text[1..];
                text = text.Trim();
                if (text.IsEmpty) continue;
                int split = text.IndexOf("----", StringComparison.Ordinal);
                if (split < 0 || !HasNumberedLabel(text[..split].Trim(), "demo") ||
                    !HasNumberedLabel(text[(split + 4)..].Trim(), "mock"))
                    throw new InvalidDataException($"第 {lineNo} 行格式不符。只接受 demo001----mock001 这类演示数据。");
                if (rows.Count == MaxRows) throw new InvalidDataException("单次演示最多支持 5,000 行。");
                rows.Add(new DemoRow(text[..split].Trim().ToString()));
            }
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("演示文件须为 UTF-8 编码。");
        }
        token.ThrowIfCancellationRequested();
        if (rows.Count == 0) throw new InvalidDataException("文件中没有可用的演示行。");
        return new LocalDemo(rows, clock);
    }

    private static bool HasNumberedLabel(ReadOnlySpan<char> text, string prefix)
    {
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var digits = text[prefix.Length..];
        if (digits.Length is < 1 or > 6) return false;
        foreach (char ch in digits) if (!char.IsAsciiDigit(ch)) return false;
        return true;
    }

    internal static async Task WriteSampleAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!string.Equals(Path.GetExtension(path), ".txt", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请保存为 .txt 文件。");
        var bytes = StrictUtf8.GetBytes(string.Concat(Enumerable.Range(1, 12)
            .Select(n => FormattableString.Invariant($"demo{n:000}----mock{n:000}\r\n"))));
        using var span = DebugTrace.Measure("local.sample.write", bytes.Length);
        try
        {
            await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
            await stream.WriteAsync(bytes, token);
            await stream.FlushAsync(token);
        }
        catch (OperationCanceledException) { DebugTrace.Mark("local.cancelled"); throw; }
        catch { span.Fail(); throw; }
    }

    // The UI timer animates a limited number of rows. Each duration and result is
    // independent of the input text. No verification or network request takes place.
    internal void Start(int concurrency)
    {
        if (Running) throw new InvalidOperationException("请先停止本次模拟。");
        if (concurrency is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(concurrency));
        limit = concurrency;
        next = Correct = Incorrect = 0;
        visible.Clear();
        foreach (var row in Rows) { row.Status = "等待中"; row.DelaySeconds = 0; }
        Cancelled = false;
        Running = true;
        Fill(clock.GetTimestamp());
    }

    private void Fill(long now)
    {
        while (visible.Count < limit && next < Rows.Count)
        {
            var row = Rows[next++];
            row.DelaySeconds = Random.Shared.Next(3, 6);
            row.Status = "模拟中";
            visible.Add((row, now));
        }
    }

    internal void Tick()
    {
        if (!Running) return;
        var now = clock.GetTimestamp();
        for (int i = visible.Count - 1; i >= 0; --i)
        {
            var (row, start) = visible[i];
            if (clock.GetElapsedTime(start, now) < TimeSpan.FromSeconds(row.DelaySeconds)) continue;
            if (Random.Shared.Next(2) == 0) { row.Status = "模拟密码正确"; Correct++; }
            else { row.Status = "模拟密码错误"; Incorrect++; }
            visible.RemoveAt(i);
        }
        Fill(now);
        Running = visible.Count != 0;
    }

    internal void Stop()
    {
        if (!Running) return;
        foreach (var (row, _) in visible) row.Status = "已停止";
        for (int i = next; i < Rows.Count; ++i) Rows[i].Status = "未开始";
        visible.Clear();
        Running = false;
        Cancelled = true;
    }
}
