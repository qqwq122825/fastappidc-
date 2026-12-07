using System.Windows.Forms;

namespace SingleProcessPreview;

// Run on DashboardUiTest's STA. All leases, databases, and the restart are
// scoped to a test-created directory. No production database is opened.
internal static class PortableSqliteChecks
{
    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static string WriteDatabase(string directory, int count, int category)
    {
        using var db = new SimulationStore(directory, count);
        var rows = Enumerable.Range(1, count).Select(n => new StoredOutcome(n, category, 0, n * 37)).ToArray();
        db.Append(rows, rows.Length);
        db.Finish(true);
        return db.FilePath;
    }

    private static bool Matches(string file, string directory, int count, int category)
    {
        if (!SamePath(Path.GetDirectoryName(file)!, directory)) return false;
        var stats = SimulationStore.Inspect(file);
        var groups = SimulationStore.InspectCategories(file);
        return stats == ((long)count, (long)count, 1) && groups.Length == 8 &&
            groups[category - 1] == count && groups.Sum() == count;
    }

    internal static async Task<int> RunAsync(DashboardForm owner)
    {
        int stage = 930;
        DirectoryInfo? sandbox = null;
        try
        {
            sandbox = Directory.CreateTempSubdirectory("PortableDatabase-");
            string a = Path.Combine(sandbox.FullName, "Alpha.exe");
            string b = Path.Combine(sandbox.FullName, "另一份.exe");
            string expectedA = Path.Combine(sandbox.FullName, "Alpha", "data", "task");
            string expectedA2 = Path.Combine(sandbox.FullName, "Alpha", "instances", "2", "data", "task");
            string expectedB = Path.Combine(sandbox.FullName, "另一份", "data", "task");
            string[] files;
            byte[] saved;
            using (var primary = PortableStorage.Acquire(a))
            using (var secondary = PortableStorage.Acquire(a))
            using (var renamed = PortableStorage.Acquire(b))
            {
                if ((primary.Slot, secondary.Slot, renamed.Slot) != (1, 2, 1) ||
                    !SamePath(primary.TasksPath, expectedA) || !SamePath(secondary.TasksPath, expectedA2) ||
                    !SamePath(renamed.TasksPath, expectedB)) return stage;
                stage = 931;
                files = await Task.WhenAll(
                    Task.Run(() => WriteDatabase(primary.TasksPath, 2, 1)),
                    Task.Run(() => WriteDatabase(secondary.TasksPath, 5, 3)),
                    Task.Run(() => WriteDatabase(renamed.TasksPath, 3, 6)));
                if (!Matches(files[0], expectedA, 2, 1) || !Matches(files[1], expectedA2, 5, 3) ||
                    !Matches(files[2], expectedB, 3, 6)) return stage;

                stage = 932;
                saved = await File.ReadAllBytesAsync(files[0]);
                // Slot 2 can finish another transaction even when the primary database cannot be opened.
                using (var held = new FileStream(files[0], FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var next = await Task.Run(() => WriteDatabase(secondary.TasksPath, 4, 8));
                    if (!Matches(next, expectedA2, 4, 8) || next == files[1]) return stage;
                }
                var afterSecond = await File.ReadAllBytesAsync(files[0]);
                if (!saved.AsSpan().SequenceEqual(afterSecond) ||
                    Directory.EnumerateFiles(expectedA, "*.db").Count() != 1 ||
                    Directory.EnumerateFiles(expectedA2, "*.db").Count() != 2 ||
                    Directory.EnumerateFiles(expectedB, "*.db").Count() != 1) return stage;
            }

            stage = 933;
            using (var restarted = PortableStorage.Acquire(a))
            using (var held = new FileStream(files[0], FileMode.Open, FileAccess.Read, FileShare.None))
            using (var window = new DashboardForm { ResultDirectory = restarted.TasksPath, ShowInTaskbar = false, Opacity = 0 })
            {
                if (restarted.Slot != 1 || !SamePath(restarted.TasksPath, expectedA)) return stage;
                window.Show(owner);
                await Task.Delay(1150);
                var grid = window.Controls.Find("scaleGrid", true).OfType<DataGridView>().Single();
                var directory = window.Controls.Find("scaleTaskDirectory", true).OfType<TextBox>().Single();
                if (!directory.ReadOnly || !SamePath(directory.Text, expectedA) || grid.RowCount != 0 ||
                    window.LastDatabase != null || window.CaptureExport(0) != null ||
                    SimulationView.Current is not { Total: 0, Completed: 0, Active: 0 }) return stage;
                window.Close();
            }
            stage = 934;
            var afterRestart = await File.ReadAllBytesAsync(files[0]);
            if (!saved.AsSpan().SequenceEqual(afterRestart) ||
                !Matches(files[0], expectedA, 2, 1) || !Matches(files[1], expectedA2, 5, 3) ||
                !Matches(files[2], expectedB, 3, 6)) return stage;
            return 0;
        }
        catch (Exception) { return stage; }
        finally { try { sandbox?.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
