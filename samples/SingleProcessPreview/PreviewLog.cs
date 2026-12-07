using System.Text;
using System.Threading.Channels;

namespace SingleProcessPreview;

internal enum PreviewEvent
{
    Opened, Closed, SimulationStarted, Paused, Resumed, Stopped, Completed, Cleared,
    FileTestStarted, FileTestFinished, FileTestCancelled, SimulationError, FileTestError,
    LocalImportError, WebError
}

// Lifecycle events only. A log item cannot retain a model, a source path, an exception or its message.
internal sealed class PreviewLog : IDisposable
{
    private readonly record struct Item(DateTimeOffset Time, PreviewEvent Kind, int Total, int Completed,
        string? ErrorType);

    // Set before creating any test windows. SelfTest uses its own temporary sinks.
    internal static bool Testing { get; set; }
    private static readonly Lazy<PreviewLog> Default = new(() => new PreviewLog(null, disabled: Testing));
    internal static PreviewLog App => Default.Value;

    private readonly Channel<Item> items = Channel.CreateBounded<Item>(new BoundedChannelOptions(256)
    {
        SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false,
        FullMode = BoundedChannelFullMode.Wait // Only TryWrite is used. A full queue returns false.
    });
    private readonly Task writer;
    private readonly bool disabled;
    private int lost, disposed;
    internal bool HasLoss => Volatile.Read(ref lost) != 0;

    private PreviewLog(string? directory, int limit = 1_048_576, bool disabled = false)
    {
        this.disabled = disabled;
        writer = disabled ? Task.CompletedTask : Task.Run(() => WriteAsync(directory, limit));
    }

    internal void Record(PreviewEvent kind, int total = 0, int completed = 0, Exception? error = null)
    {
        if (disabled) return;
        var name = error?.GetType().Name;
        if (name is { Length: > 64 }) name = name[..64];
        if (!items.Writer.TryWrite(new Item(DateTimeOffset.UtcNow, kind, total, completed, name)))
            Volatile.Write(ref lost, 1);
    }

    private async Task WriteAsync(string? directory, int limit)
    {
        try
        {
            if (directory is null)
            {
                string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(root)) throw new IOException();
                directory = Path.Combine(root, "SingleProcessPreview", "logs");
            }
            Directory.CreateDirectory(directory);
            using var run = new Sink(Path.Combine(directory, "run.log"), limit);
            using var errors = new Sink(Path.Combine(directory, "error.log"), limit);
            while (await items.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                // Batch small bursts without a permanent wake-up timer. No disk work on the caller.
                if (Volatile.Read(ref disposed) == 0) await Task.Delay(250).ConfigureAwait(false);
                int budget = 256;
                while (budget-- > 0 && items.Reader.TryRead(out var item))
                {
                    bool fault = item.ErrorType is not null || item.Kind is PreviewEvent.SimulationError
                        or PreviewEvent.FileTestError or PreviewEvent.LocalImportError or PreviewEvent.WebError;
                    var target = fault ? errors : run;
                    try { target.Append(item); }
                    catch (Exception) { Volatile.Write(ref lost, 1); }
                }
                try { run.Flush(); } catch (Exception) { Volatile.Write(ref lost, 1); }
                try { errors.Flush(); } catch (Exception) { Volatile.Write(ref lost, 1); }
            }
        }
        catch (Exception)
        {
            Volatile.Write(ref lost, 1);
            items.Writer.TryComplete();
        }
    }

    private sealed class Sink(string path, int limit) : IDisposable
    {
        private FileStream? stream;
        private bool dirty;

        public void Append(Item item)
        {
            var bytes = Encoding.UTF8.GetBytes(FormattableString.Invariant(
                $"{item.Time:O} {item.Kind} total={item.Total} completed={item.Completed} error={item.ErrorType ?? "-"}\n"));
            stream ??= Open();
            if (stream.Position + bytes.Length > limit)
            {
                Dispose();
                File.Move(path, path + ".1", overwrite: true);
                stream = Open();
            }
            stream.Write(bytes);
            dirty = true;
        }

        private FileStream Open() => new(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096);

        public void Flush()
        {
            if (!dirty) return;
            stream?.Flush();
            dirty = false;
        }

        public void Dispose()
        {
            var file = stream;
            stream = null;
            dirty = false;
            file?.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        items.Writer.TryComplete();
        try { if (!writer.Wait(1500)) Volatile.Write(ref lost, 1); }
        catch (Exception) { Volatile.Write(ref lost, 1); }
    }

    internal static int SelfTest()
    {
        DirectoryInfo? temp = null;
        int step = 280;
        try
        {
            temp = Directory.CreateTempSubdirectory("PreviewLog-");
            var log = new PreviewLog(temp.FullName, 512);
            using (log)
            {
                for (int i = 0; i < 32; i++)
                {
                    log.Record(PreviewEvent.Completed, 32, i);
                    log.Record(PreviewEvent.FileTestError, error: new IOException("secret-sentinel"));
                }
            }
            step = 281;
            if (log.HasLoss || temp.GetFiles().Length != 4) return step;
            step = 282;
            foreach (var file in temp.GetFiles())
            {
                var value = File.ReadAllText(file.FullName);
                if (file.Length is < 1 or > 512 || value.Contains("secret-sentinel")) return step;
                if (file.Name.StartsWith("run.", StringComparison.Ordinal))
                {
                    if (!value.Contains("Completed") || value.Contains("IOException")) return step;
                }
                else if (!value.Contains("FileTestError") || !value.Contains("IOException")) return step;
            }
            step = 283;
            log.Record(PreviewEvent.Opened);
            if (!log.HasLoss) return step;
            step = 284;
            // The directory is deliberately an ordinary file. Failure must remain observable and contained.
            var unavailable = new PreviewLog(Path.Combine(temp.FullName, "run.log"));
            using (unavailable) unavailable.Record(PreviewEvent.Opened);
            if (!unavailable.HasLoss) return step;
            step = 285;
            temp.Delete(true);
            temp = null;
            return 0;
        }
        catch (Exception) { return step; }
        finally { try { temp?.Delete(true); } catch (Exception) { } }
    }
}
