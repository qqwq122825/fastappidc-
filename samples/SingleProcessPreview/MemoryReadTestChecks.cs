namespace SingleProcessPreview;

internal static class MemoryReadTestChecks
{
    private sealed class CancelWrite(CancellationTokenSource source) : IProgress<ReadTestProgress>
    {
        public void Report(ReadTestProgress item)
        {
            if (!item.Reading && item.Rows == 4096) source.Cancel();
        }
    }

    private sealed class ReaderProbe(CancellationTokenSource? cancel = null) : IProgress<ReadTestProgress>
    {
        internal int First, Last;
        public void Report(ReadTestProgress progress)
        {
            if (!progress.Reading) return;
            if (First == 0) First = progress.Rows;
            Last = progress.Rows;
            cancel?.Cancel();
        }
    }

    internal static int Run()
    {
        const long mib = 1024L * 1024;
        const int count = 81_005; // crosses both the 1 MiB fill and 4,096-row verification boundaries
        const int bytes = count * 13;
        int step = 300;
        DirectoryInfo? folder = null;
        try
        {
            if (SyntheticReadTest.Budget(4096 * mib, 3800 * mib, 1000 * mib, 160 * mib) != 384 * mib)
                return step;
            step = 301;
            if (SyntheticReadTest.Budget(4096 * mib, 3800 * mib, 3600 * mib, 160 * mib) != 0 ||
                SyntheticReadTest.Budget(512 * mib, 3800 * mib, 100 * mib, 280 * mib) != 0 ||
                SyntheticReadTest.Budget(4096 * mib, 3800 * mib, 0, 120 * mib) != 0) return step;
            step = 302;
            if (SyntheticReadTest.Budget(4096 * mib, 3800 * mib, 3204 * mib, 160 * mib) != 340 * mib / 6)
                return step;
            step = 303;
            var observer = new ReaderProbe();
            var full = SyntheticReadTest.RunFixture(count, observer, CancellationToken.None, bytes);
            if (!full.WholeFile || full.BufferBytes != bytes || full.Bytes != bytes || full.Rows != count ||
                observer.First != 4096 || observer.Last != count) return step;
            step = 304;
            var low = SyntheticReadTest.RunFixture(count, null, CancellationToken.None, bytes - 1);
            if (low.WholeFile || low.BufferBytes != 4096 * 13 || low.Bytes != full.Bytes || low.Rows != count)
                return step;
            step = 305;
            var small = SyntheticReadTest.RunFixture(1, null, CancellationToken.None, 13);
            if (!small.WholeFile || small.Bytes != 13 || small.BufferBytes != 4096 * 13) return step;
            step = 306;
            using var cancel = new CancellationTokenSource();
            var probe = new ReaderProbe(cancel);
            try { SyntheticReadTest.RunFixture(count, probe, cancel.Token, bytes); return step; }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            if (probe.First != 4096 || probe.Last != probe.First) return step;
            step = 307;
            var auto = SyntheticReadTest.Run(count, null, CancellationToken.None, autoBuffer: true);
            if (auto.Rows != count || auto.Bytes != bytes ||
                auto.BufferBytes != (auto.WholeFile ? bytes : 4096 * 13)) return step;
            step = 308;
            folder = Directory.CreateTempSubdirectory("OrdinalCheck-");
            string sample = Path.Combine(folder.FullName, "sample.txt");
            var saved = SyntheticReadTest.SaveSample(sample, count, null, CancellationToken.None);
            if (saved.Rows != count || saved.Bytes != bytes || new FileInfo(sample).Length != bytes) return step;
            step = 309;
            foreach (bool useAuto in new[] { false, true })
            {
                var check = SyntheticReadTest.CheckSample(sample, null, CancellationToken.None, useAuto);
                if (check.Rows != count || check.Bytes != bytes || check.Labels != null || (!useAuto && check.WholeFile)) return step;
            }
            step = 310;
            try { SyntheticReadTest.SaveSample(sample, 2, null, CancellationToken.None); return step; }
            catch (IOException) { }
            if (new FileInfo(sample).Length != bytes) return step;
            step = 311;
            string cancelled = Path.Combine(folder.FullName, "cancelled.txt");
            using var stopWrite = new CancellationTokenSource();
            try
            {
                SyntheticReadTest.SaveSample(cancelled, count, new CancelWrite(stopWrite), stopWrite.Token);
                return step;
            }
            catch (OperationCanceledException) when (stopWrite.IsCancellationRequested) { }
            if (folder.GetFileSystemInfos().Length != 1 || File.Exists(cancelled)) return step;
            step = 312;
            using var stopRead = new CancellationTokenSource();
            try
            {
                SyntheticReadTest.CheckSample(sample, new ReaderProbe(stopRead), stopRead.Token, true);
                return step;
            }
            catch (OperationCanceledException) when (stopRead.IsCancellationRequested) { }
            if (new FileInfo(sample).Length != bytes) return step;
            step = 313;
            foreach (var invalid in new[] { "", "ROW-00000001\r\n", "ROW-00000002\n", "ROW-00000001\nROW-00000003\n",
                "ROW-00000001\nROW-0000000X\n", "ROW-00000001\nCOL-00000002\n" })
            {
                File.WriteAllText(sample, invalid);
                try { SyntheticReadTest.CheckSample(sample, null, CancellationToken.None, true); return step; }
                catch (InvalidDataException) { }
            }
            // A different checkpoint for each case. Do not catch IOException or
            // ArgumentException here. Rejection must report the expected validation failure.
            step = 401;
            foreach (var path in new[] { "relative.txt", @"\\server\share\sample.txt", @"\\.\pipe\sample.txt",
                @"\\?\C:\sample.txt", Path.Combine(folder.FullName, "NUL.txt"), sample + ":data.txt",
                Path.ChangeExtension(sample, ".csv"), Path.Combine(folder.FullName, "LPT1.txt"),
                Path.Combine(folder.FullName, "AUX", "demo.txt") })
            {
                try { SyntheticReadTest.CheckSample(path, null, CancellationToken.None, false); return step; }
                catch (InvalidDataException) { }
                step++;
            }
            step = 316;
            File.WriteAllText(sample, "\uFEFF \t\r\nDeMo1----mOcK12345678\n\n" +
                "demo00000001----mock1\r\ndemo00000001----mock1");
            foreach (bool useAuto in new[] { true, false })
            {
                var r = SyntheticReadTest.CheckSample(sample, null, CancellationToken.None, useAuto);
                if (r.Rows != 3 || r.Bytes != new FileInfo(sample).Length || (!useAuto && r.WholeFile)) return step;
                var labels = r.Labels;
                if (labels is not { Count: 3 } || labels.Account(1) != "demo1" ||
                    labels.Password(1) != "mock12345678" || labels.Account(2) != "demo00000001" ||
                    labels.Password(2) != "mock1" || labels.Account(3) != labels.Account(2) ||
                    labels.Password(3) != labels.Password(2)) return step;
                try { labels.Account(0); return step; } catch (ArgumentOutOfRangeException) { }
                try { labels.Password(4); return step; } catch (ArgumentOutOfRangeException) { }
            }
            step = 317;
            const string valid = "demo1----mock2";
            foreach (var invalid in new[] { "demo----mock2", "demo1----mock", "demo123456789----mock1",
                "demo1----mock123456789", "test1----mock2", "demo1----test2", "DEMO1----mock０",
                "demo1-----mock1", "demo1----mock1----mock2", "ROW-00000001", valid + "\r",
                new string(' ', 81), "demo123----mock4\uFEFF" })
            {
                File.WriteAllText(sample, valid + "\n" + invalid);
                try { SyntheticReadTest.CheckSample(sample, null, CancellationToken.None, false); return step; }
                catch (InvalidDataException error) { if (!error.Message.Contains("第 2 行")) return step; }
            }
            File.WriteAllText(sample, "ROW-00000001\n" + valid + "\n");
            try { SyntheticReadTest.CheckSample(sample, null, CancellationToken.None, true); return step; }
            catch (InvalidDataException) { }
            byte[] badEncoding = [.. "demo1----mock2\n"u8, 0xff, 10];
            File.WriteAllBytes(sample, badEncoding);
            try { SyntheticReadTest.CheckSample(sample, null, CancellationToken.None, true); return step; }
            catch (InvalidDataException) { }
            step = 318;
            // Force CR and LF to straddle a read boundary, including a maximal length line.
            using (var stream = new StreamWriter(sample, false, new System.Text.UTF8Encoding(false)))
            {
                for (int i = 0; i < 3548; ++i) stream.Write(valid + "\n");
                stream.Write(new string(' ', 13) + valid + "\r\n");
                stream.Write(new string(' ', 66) + valid + "\r\n");
                stream.Write(valid);
            }
            var block = SyntheticReadTest.CheckSample(sample, null, CancellationToken.None, false);
            if (block.Rows != 3551 || block.BufferBytes != 4096 * 13 || block.WholeFile) return step;
            step = 319;
            using var stopDemo = new CancellationTokenSource();
            try
            {
                SyntheticReadTest.CheckSample(sample, new ReaderProbe(stopDemo), stopDemo.Token, false);
                return step;
            }
            catch (OperationCanceledException) when (stopDemo.IsCancellationRequested) { }
            // Random access on both sides of a label page, even if the source file is gone.
            step = 446;
            using (var text = new StreamWriter(sample, false, new System.Text.UTF8Encoding(false)))
            {
                for (int i = 0; i < 4095; ++i) text.WriteLine("demo99999999----mock00000000");
                text.WriteLine("dEmO012----MOCK0067");
                text.WriteLine();
                text.Write("demo0----mock1");
            }
            var indexed = SyntheticReadTest.CheckSample(sample, null, CancellationToken.None, false).Labels;
            File.Delete(sample);
            if (indexed is not { Count: 4097 } || indexed.Account(4095) != "demo99999999" ||
                indexed.Password(4095) != "mock00000000" || indexed.Account(4096) != "demo012" ||
                indexed.Password(4096) != "mock0067" || indexed.Account(4097) != "demo0" ||
                indexed.Password(4097) != "mock1") return step;
            step = 315;
            folder.Delete(true);
            folder = null;
            return 0;
        }
        catch (Exception) { return step; }
        finally
        {
            try { folder?.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
