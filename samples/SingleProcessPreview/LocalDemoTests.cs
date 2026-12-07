using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SingleProcessPreview;

// Offline fixtures only. Each failed check returns its step number, never the input or an exception.
internal static class LocalDemoTests
{
    private sealed class ManualClock : TimeProvider
    {
        private long ticks = TimeSpan.TicksPerDay;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(ticks);
        internal void Advance(int milliseconds) => ticks += milliseconds * TimeSpan.TicksPerMillisecond;
    }

    internal static async Task<int> RunAsync()
    {
        DirectoryInfo? root = null;
        int step = 51;
        try
        {
            root = Directory.CreateTempSubdirectory("PreviewSelfTest-");
            var sample = Path.Combine(root.FullName, "sample.txt");
            var path = Path.Combine(root.FullName, "input.txt");
            var clock = new ManualClock();
            var token = CancellationToken.None;
            await LocalDemo.WriteSampleAsync(sample, token);
            if ((await LocalDemo.LoadAsync(sample, token, clock)).Rows.Count is < 1 or > 5000) return step;

            // 52-54: trim, skip blanks, retain duplicates, support independent 1..6 digit suffixes.
            step = 52;
            const string first = "demo001----mock913957";
            string data = $"  {first}  \r\n\n DeMo1234----MoCk77 \n\t\n{first}\n" +
                          "demo1----mock2\ndemo000000----mock999999\ndemo3----mock44\ndemo4----mock89";
            await File.WriteAllTextAsync(path, data, new UTF8Encoding(true), token);
            var demo = await LocalDemo.LoadAsync(path, token, clock);
            if (demo.Rows.Count != 7 || !demo.Rows[0].Name.Equals("demo001", StringComparison.OrdinalIgnoreCase) ||
                !demo.Rows[1].Name.Equals("demo1234", StringComparison.OrdinalIgnoreCase) ||
                demo.Rows[2].Name != demo.Rows[0].Name) return step;
            step = 53;
            if (demo.Running || demo.Cancelled || demo.Completed != 0 || demo.Active != 0 ||
                demo.Correct != 0 || demo.Incorrect != 0 || demo.Rows.Any(r => r.DelaySeconds != 0)) return step;
            step = 54;
            if (LeaksValue(demo)) return step;

            // 55: cancellation must not turn into a successful or partially populated load.
            step = 55;
            try { await LocalDemo.LoadAsync(path, new CancellationToken(true), clock); return step; }
            catch (OperationCanceledException) { }

            // 56-66: reject the entire file if any line is malformed. No input values in errors.
            step = 56;
            foreach (string invalid in new[]
            {
                "", "  \r\n\t\n", "other123----mock913957", "demo1----other913957",
                "demo----mock1", "demo1----mock", "demo1234567----mock1", "demo1----mock1234567",
                "demo1---mock2", "demo1----mock2----mock3", first + "\nINVALID-SENTINEL----mock913957"
            })
            {
                await File.WriteAllTextAsync(path, invalid, token);
                if (!await InvalidAsync(path, clock)) return step;
                step++;
            }
            step = 67; // Invalid UTF-8, following an otherwise valid row.
            byte[] damaged = [.. Encoding.UTF8.GetBytes(first + "\n"), 0xC3, 0x28];
            await File.WriteAllBytesAsync(path, damaged, token);
            if (!await InvalidAsync(path, clock)) return step;

            // 68-71: exact limits are included. The byte limit is independent of the row limit.
            step = 68;
            await File.WriteAllTextAsync(path, string.Concat(Enumerable.Repeat(first + "\n", 5000)), token);
            if ((await LocalDemo.LoadAsync(path, token, clock)).Rows.Count != 5000) return step;
            step = 69;
            await File.AppendAllTextAsync(path, first, token);
            if (!await InvalidAsync(path, clock)) return step;
            step = 70;
            const int limit = 1024 * 1024;
            var padded = new StringBuilder(limit).Append(first).Append('\n');
            while (padded.Length + 256 <= limit) padded.Append(' ', 255).Append('\n');
            padded.Append(' ', limit - padded.Length);
            await File.WriteAllTextAsync(path, padded.ToString(), new UTF8Encoding(false), token);
            if (new FileInfo(path).Length != limit ||
                (await LocalDemo.LoadAsync(path, token, clock)).Rows.Count != 1) return step;
            step = 71;
            await File.AppendAllTextAsync(path, " ", token);
            if (!await InvalidAsync(path, clock)) return step;

            // 72-75: reject bad concurrency and a second start without disturbing the first run.
            step = 72;
            try { demo.Start(0); return step; } catch (ArgumentOutOfRangeException) { }
            step = 73;
            try { demo.Start(21); return step; } catch (ArgumentOutOfRangeException) { }
            step = 74;
            demo.Start(2);
            if (!demo.Running || demo.Active != 2 || demo.Completed != 0 || demo.Cancelled) return step;
            step = 75;
            try { demo.Start(1); return step; } catch (InvalidOperationException) { }

            // 76-80: the first pair cannot finish before 3 s and must finish by 5 s.
            step = 76;
            var delays = demo.Rows.Where(r => r.DelaySeconds != 0).Select(r => r.DelaySeconds).ToArray();
            if (delays.Length != 2 || delays.Any(d => d is < 3 or > 5)) return step;
            step = 77;
            clock.Advance(2999);
            demo.Tick();
            if (demo.Completed != 0 || demo.Active != 2 || !demo.Running) return step;
            step = 78;
            clock.Advance(2001);
            demo.Tick();
            if (demo.Completed != 2 || demo.Active != 2 || !CountsMatch(demo)) return step;
            step = 79;
            demo.Stop();
            if (demo.Running || !demo.Cancelled || demo.Active != 0 || demo.Completed != 2) return step;
            step = 80;
            clock.Advance(30000);
            demo.Tick();
            if (demo.Completed != 2 || demo.Active != 0 || !demo.Cancelled || !CountsMatch(demo)) return step;

            // 81-85: no old completions survive a restart; fill each available slot until drained.
            step = 81;
            demo.Start(1);
            if (!demo.Running || demo.Cancelled || demo.Completed != 0 || demo.Active != 1 ||
                !CountsMatch(demo) || demo.Rows.Count(r => r.DelaySeconds != 0) != 1) return step;
            for (int done = 0; done < demo.Rows.Count; done++)
            {
                step = 82;
                var delay = demo.Rows[done].DelaySeconds;
                if (delay is < 3 or > 5) return step;
                step = 83;
                clock.Advance(delay * 1000 - 1);
                demo.Tick();
                if (demo.Completed != done || demo.Active != 1 || !CountsMatch(demo)) return step;
                step = 84;
                clock.Advance(1);
                demo.Tick();
                int remaining = demo.Rows.Count - done - 1;
                if (demo.Completed != done + 1 || demo.Active != Math.Min(1, remaining) ||
                    demo.Running != (remaining > 0) || !CountsMatch(demo)) return step;
            }
            step = 85;
            if (demo.Cancelled || LeaksValue(demo)) return step;

            // 86-89: restarting a completed run at maximum concurrency uses only available rows.
            step = 86;
            demo.Start(20);
            if (demo.Active != demo.Rows.Count || !demo.Running || demo.Completed != 0 ||
                demo.Cancelled || !CountsMatch(demo)) return step;
            step = 87;
            if (demo.Rows.Any(row => row.DelaySeconds is < 3 or > 5)) return step;
            step = 88;
            clock.Advance(5000);
            demo.Tick();
            if (demo.Completed != demo.Rows.Count || demo.Active != 0 || demo.Running ||
                demo.Cancelled || !CountsMatch(demo)) return step;
            step = 89;
            clock.Advance(5000);
            demo.Tick();
            if (demo.Completed != demo.Rows.Count || !CountsMatch(demo) || LeaksValue(demo)) return step;
            step = 90;
            root.Delete(true);
            root = null;
            return 0;
        }
        catch (Exception) { return step; }
        finally
        {
            try { root?.Delete(true); }
            catch (Exception) { /* Retain the first failure code. No path or data in output. */ }
        }
    }

    private static bool CountsMatch(LocalDemo demo) =>
        demo.Correct + demo.Incorrect == demo.Completed &&
        demo.Rows.Count(r => r.Status == "模拟密码正确") == demo.Correct &&
        demo.Rows.Count(r => r.Status == "模拟密码错误") == demo.Incorrect &&
        demo.Rows.Count(r => r.Status == "模拟中") == demo.Active;

    private static bool LeaksValue(LocalDemo demo) => demo.Rows.Any(row =>
        row.Name.Contains("----", StringComparison.Ordinal) ||
        $"{row.Name} {row.Status} {row}".Contains("mock", StringComparison.OrdinalIgnoreCase));

    private static async Task<bool> InvalidAsync(string path, TimeProvider clock)
    {
        try { await LocalDemo.LoadAsync(path, CancellationToken.None, clock); return false; }
        catch (InvalidDataException error)
        {
            return !error.Message.Contains("913957", StringComparison.Ordinal) &&
                   !error.Message.Contains("INVALID-SENTINEL", StringComparison.Ordinal);
        }
    }
}
