namespace SingleProcessPreview;

internal static class PortableStorageChecks
{
    internal static int Run()
    {
        int step = 921;
        string sandbox = Path.Combine(PortableStorage.Current.TempPath, $"路径 测试-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(sandbox);
            string owner = Path.Combine(sandbox, "演示 工具.v2.exe");
            string expected = Path.Combine(sandbox, "演示 工具.v2");
            if (!Path.IsPathFullyQualified(PortableStorage.Current.RootPath)
                || PortableStorage.RootFor(owner) != expected) return step;
            try { PortableStorage.RootFor("relative.exe"); return step; } catch (ArgumentException) { }

            step = 922;
            // A marker left by a forcibly stopped instance has no live owner.
            Directory.CreateDirectory(expected);
            File.WriteAllText(Path.Combine(expected, ".instance.lock"), "stale");
            string oldTask = Path.Combine(expected, "data", "task", "legacy.db");
            Directory.CreateDirectory(Path.GetDirectoryName(oldTask)!);
            using var previous = new FileStream(oldTask, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            previous.WriteByte(41);
            using var first = PortableStorage.Acquire(owner);
            if (first.Slot != 1 || first.RootPath != expected ||
                first.TasksPath != Path.Combine(expected, "data", "task") ||
                first.LogsPath != Path.Combine(expected, "logs") ||
                first.DebugPath != Path.Combine(expected, "logs", "debug") ||
                first.TempPath != Path.Combine(expected, "temp") ||
                !Directory.Exists(first.TasksPath) || !Directory.Exists(first.LogsPath) ||
                !Directory.Exists(first.TempPath) || Directory.Exists(first.DebugPath)) return step;
            step = 923;
            using var second = PortableStorage.Acquire(owner);
            using var third = PortableStorage.Acquire(owner);
            if (second.Slot != 2 || second.RootPath != Path.Combine(expected, "instances", "2") ||
                third.Slot != 3 || third.RootPath != Path.Combine(expected, "instances", "3")) return step;

            step = 924;
            second.Dispose();
            using var reusedSecond = PortableStorage.Acquire(owner);
            if (reusedSecond.Slot != 2 || reusedSecond.RootPath != second.RootPath) return step;
            first.Dispose();
            using var reusedFirst = PortableStorage.Acquire(owner);
            if (reusedFirst.Slot != 1 || reusedFirst.RootPath != first.RootPath) return step;
            previous.Position = 0;
            if (previous.ReadByte() != 41 || previous.Length != 1) return step;

            step = 925;
            string renamed = Path.Combine(sandbox, "another.exe");
            using var sibling = PortableStorage.Acquire(renamed);
            if (sibling.Slot != 1 || sibling.RootPath != Path.Combine(sandbox, "another") ||
                File.Exists(Path.Combine(sibling.TasksPath, "legacy.db"))) return step;
            // A file in place of either the root or the task directory is not a busy instance.
            step = 926;
            string blocked = Path.Combine(sandbox, "blocked.exe");
            string root = PortableStorage.RootFor(blocked);
            File.WriteAllText(root, "keep");
            try { using var unexpected = PortableStorage.Acquire(blocked); return step; }
            catch (IOException) { }
            if (File.ReadAllText(root) != "keep") return step;
            File.Delete(root);
            Directory.CreateDirectory(Path.Combine(root, "data"));
            string collision = Path.Combine(root, "data", "task");
            File.WriteAllText(collision, "keep");
            try { using var unexpected = PortableStorage.Acquire(blocked); return step; }
            catch (IOException) { }
            if (Directory.Exists(Path.Combine(root, "instances")) || File.ReadAllText(collision) != "keep") return step;
            File.Delete(collision);
            using var repaired = PortableStorage.Acquire(blocked);
            if (repaired.Slot != 1) return step;

            step = 927;
            if (!PortableStorage.IsLockConflict(new IOException("share", unchecked((int)0x80070020))) ||
                !PortableStorage.IsLockConflict(new IOException("lock", unchecked((int)0x80070021))) ||
                PortableStorage.IsLockConflict(new IOException("denied", unchecked((int)0x80070005))) ||
                PortableStorage.IsLockConflict(new IOException("disk full", unchecked((int)0x80070070)))) return step;
            return 0;
        }
        catch (Exception) { return step; }
        finally
        {
            try { Directory.Delete(sandbox, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
