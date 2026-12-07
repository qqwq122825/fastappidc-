using System.Globalization;
using System.Security;

namespace SingleProcessPreview;

// A workspace is owned by its open lock handle. The marker deliberately stays on disk:
// a leftover marker after a crash is reusable as soon as the OS releases its handle.
internal sealed class PortableStorage : IDisposable
{
    private static PortableStorage? current;
    private FileStream? lease;

    private PortableStorage(string root, int slot, FileStream handle)
    {
        RootPath = root;
        Slot = slot;
        TasksPath = Path.Combine(root, "data", "task");
        LogsPath = Path.Combine(root, "logs");
        DebugPath = Path.Combine(LogsPath, "debug");
        TempPath = Path.Combine(root, "temp");
        lease = handle;
    }

    internal static PortableStorage Current => Volatile.Read(ref current)
        ?? throw new InvalidOperationException("尚未打开本实例的数据目录。");
    internal int Slot { get; }
    internal string RootPath { get; }
    internal string TasksPath { get; }
    internal string LogsPath { get; }
    internal string DebugPath { get; }
    internal string TempPath { get; }

    internal static PortableStorage StartProcess(string executablePath)
    {
        var workspace = Acquire(executablePath);
        if (Interlocked.CompareExchange(ref current, workspace, null) is not null)
        {
            workspace.Dispose();
            throw new InvalidOperationException("此进程已持有数据目录。");
        }
        return workspace;
    }

    internal static string RootFor(string executablePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (!Path.IsPathFullyQualified(executablePath))
            throw new ArgumentException("需要 EXE 的完整绝对路径。", nameof(executablePath));
        string full = Path.GetFullPath(executablePath);
        string? directory = Path.GetDirectoryName(full);
        string name = Path.GetFileNameWithoutExtension(full);
        if (directory is null || string.IsNullOrWhiteSpace(name) || name is "." or "..")
            throw new ArgumentException("无法从 EXE 名称确定数据目录。", nameof(executablePath));
        return Path.Combine(directory, name);
    }

    // Also used by isolated self-tests. This does not change the process-wide Current.
    internal static PortableStorage Acquire(string executablePath)
    {
        string first = RootFor(executablePath);
        for (int slot = 1; ; slot = checked(slot + 1))
        {
            string root = slot == 1 ? first : Path.Combine(first, "instances", slot.ToString(CultureInfo.InvariantCulture));
            try
            {
                Directory.CreateDirectory(root);
                FileStream handle;
                try
                {
                    handle = new FileStream(Path.Combine(root, ".instance.lock"), FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                }
                catch (IOException ex) when (IsLockConflict(ex))
                {
                    continue;
                }

                var result = new PortableStorage(root, slot, handle);
                try
                {
                    EnsureWritable(root);
                    EnsureWritable(result.TasksPath);
                    EnsureWritable(result.LogsPath);
                    EnsureWritable(result.TempPath);
                    return result;
                }
                catch { result.Dispose(); throw; }
            }
            catch (Exception ex) when (IsStorageError(ex))
            {
                // A data-file collision, read-only directory or failed probe is a real
                // startup error. Skipping it could silently switch an instance's data.
                throw new IOException($"无法使用实例数据目录{Environment.NewLine}{root}{Environment.NewLine}{ex.Message}", ex);
            }
        }
    }

    internal static bool IsStorageError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or SecurityException;
    internal static bool IsLockConflict(IOException ex) =>
        ex.HResult == unchecked((int)0x80070020) || ex.HResult == unchecked((int)0x80070021);

    private static void EnsureWritable(string directory)
    {
        Directory.CreateDirectory(directory);
        string name = Path.Combine(directory, $".write-check-{Guid.NewGuid():N}.tmp");
        using var check = new FileStream(name, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            1, FileOptions.DeleteOnClose);
        check.WriteByte(1);
    }

    public void Dispose()
    {
        Interlocked.CompareExchange(ref current, null, this);
        Interlocked.Exchange(ref lease, null)?.Dispose();
    }
}
