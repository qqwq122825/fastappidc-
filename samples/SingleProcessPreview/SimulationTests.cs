using System;
using System.Diagnostics;
using System.Threading;

namespace SingleProcessPreview;

// Tests use only anonymous virtual numbers and a private, generated text fixture.
// A nonzero exit identifies the failing checkpoint. Summary contains counters only.
internal static class SimulationTests
{
    private const int FullSize = 10_000_000;
    private const long End = 1_000_000_000_000L;
    internal static string Summary { get; private set; } = "";

    private sealed class Probe(int total, bool? cancelOnRead = null, CancellationTokenSource? source = null)
        : IProgress<ReadTestProgress>
    {
        internal int Written, Read;
        public void Report(ReadTestProgress item)
        {
            int previous = item.Reading ? Read : Written;
            if (item.Rows <= previous || item.Rows > total || item.Bytes != item.Rows * 13L ||
                (item.Reading ? Written != total : Read != 0)) throw new InvalidOperationException();
            if (item.Reading) Read = item.Rows;
            else Written = item.Rows;
            if (cancelOnRead == item.Reading) source?.Cancel();
        }
    }

    internal static int Run()
    {
        int step = 200;
        Summary = "";
        try
        {
            int quotaCheck = VirtualQuotaTests.Run();
            if (quotaCheck != 0) return quotaCheck;
            foreach (int size in new[] { 0, FullSize + 1 })
            {
                try { SyntheticReadTest.Run(size, null, CancellationToken.None); return step; }
                catch (ArgumentOutOfRangeException) { }
            }
            step = 201;
            try { SyntheticReadTest.Run(1, null, new CancellationToken(true)); return step; }
            catch (OperationCanceledException) { }

            // The probe runs inline so that cancellation is tested inside each phase.
            foreach (bool reading in new[] { false, true })
            {
                step = reading ? 203 : 202;
                using var cancel = new CancellationTokenSource();
                var observer = new Probe(8193, reading, cancel);
                try { SyntheticReadTest.Run(8193, observer, cancel.Token); return step; }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                if ((reading ? observer.Read : observer.Written) != 4096) return step;
            }
            step = 204;
            foreach (int n in new[] { 1, 4095, 4096, 4097 })
            {
                var observer = new Probe(n);
                var report = SyntheticReadTest.Run(n, observer, CancellationToken.None);
                if (report.Rows != n || report.Bytes != 13L * n ||
                    observer.Read != n || observer.Written != n) return step;
            }

            step = 205;
            var probe = new Probe(FullSize);
            long baseline = GC.GetAllocatedBytesForCurrentThread();
            var io = SyntheticReadTest.Run(FullSize, probe, CancellationToken.None);
            long ioAllocated = GC.GetAllocatedBytesForCurrentThread() - baseline;
            if (io.Rows != FullSize || io.Bytes != 130_000_000 || io.WriteMs < 0 || io.ReadMs < 0 ||
                probe.Written != FullSize || probe.Read != FullSize) return step;

            // Guard all range boundaries before constructing any virtual slots.
            step = 206;
            foreach (var (count, slots, timeout, retries) in new[]
            {
                (0, 1, 4000, 0), (FullSize + 1, 1, 4000, 0),
                (1, 0, 4000, 0), (1, 257, 4000, 0), (1, 1, 999, 0),
                (1, 1, 6001, 0), (1, 1, 4000, -1), (1, 1, 4000, 4)
            })
            {
                try { _ = new VirtualSimulation(count, slots, timeout, retries, 1); return step; }
                catch (ArgumentOutOfRangeException) { }
            }

            // Single-step the clock. An expired attempt may not count as a completed row.
            step = 207;
            var one = new VirtualSimulation(1, 256, 1000, 1, 42);
            if (one.Preparing != 1 || one.NowMs != 0 || !Valid(one)) return step;
            one.Advance(End, 0);
            if (one.Preparing != 1 || one.NowMs != 0) return step;
            step = 208;
            one.Advance(End, 1);
            if (one.Headers != 1 || !Valid(one)) return step;
            one.Advance(End, 1);
            if (one.Waiting != 1 || !Valid(one)) return step;
            long waitStart = one.NowMs;
            one.Advance(waitStart + 999, 10);
            if (one.Waiting != 1 || one.TimeoutEvents != 0 || one.Completed != 0) return step;
            step = 209;
            one.Advance(waitStart + 1000, 10);
            if (one.Backoff != 1 || one.TimeoutEvents != 1 || one.Completed != 0 || !Valid(one)) return step;
            one.Advance(End, 1);
            if (one.Retries != 1 || one.Headers != 1 || !Valid(one)) return step;
            one.Advance(End, 10);
            if (!one.Finished || one.TimedOut != 1 || one.TimeoutEvents != 2 || !Valid(one)) return step;
            step = 210;
            long finishedAt = one.NowMs;
            one.Stop();
            one.Advance(End, 1000);
            if (!one.Finished || one.Stopped || one.NowMs != finishedAt || !Valid(one)) return step;

            step = 211;
            var interrupted = new VirtualSimulation(100, 7, 6000, 0, 51);
            interrupted.Advance(2999, 1000);
            if (interrupted.Completed != 0 || interrupted.Active != 7 || !Valid(interrupted)) return step;
            interrupted.Advance(6000, 1000);
            if (interrupted.Completed != 7 || interrupted.Active != 7 || !Valid(interrupted)) return step;
            step = 212;
            interrupted.Stop();
            long stoppedAt = interrupted.NowMs;
            interrupted.Stop();
            interrupted.Advance(End, 1000);
            if (!interrupted.Stopped || interrupted.Finished || interrupted.Active != 0 ||
                interrupted.NowMs != stoppedAt || interrupted.Completed != 7 || !Valid(interrupted)) return step;

            step = 213;
            for (int retries = 0; retries <= 3; retries++)
            {
                var test = new VirtualSimulation(37, 4, 1000, retries, 99);
                test.Advance(End, 10000);
                if (!test.Finished || test.TimedOut != test.Total || test.Retries != 37 * retries ||
                    test.TimeoutEvents != 37 * (retries + 1) || !Valid(test)) return step;
            }

            // Changing only the event budget must not change the virtual timeline.
            step = 214;
            var chunked = new VirtualSimulation(513, 29, 4000, 2, 17);
            var whole = new VirtualSimulation(513, 29, 4000, 2, 17);
            whole.Advance(End, 50_000);
            for (int i = 0; i < 1000 && !chunked.Finished; ++i)
            {
                chunked.Advance(End, 13);
                if (!Valid(chunked)) return step;
            }
            if (!chunked.Finished || !whole.Finished || !Valid(whole) ||
                chunked.NowMs != whole.NowMs || chunked.Retries != whole.Retries ||
                chunked.TimeoutEvents != whole.TimeoutEvents || Outcomes(chunked) != Outcomes(whole)) return step;

            step = 215;
            var timer = Stopwatch.StartNew();
            baseline = GC.GetAllocatedBytesForCurrentThread();
            var full = new VirtualSimulation(FullSize, 256, 4000, 1, 2026);
            if (full.Active != 256 || !Valid(full)) return step;
            while (!full.Finished)
            {
                step = 216;
                int before = full.Completed;
                long time = full.NowMs;
                full.Advance(End, 100_000);
                if (full.Completed <= before || full.NowMs < time || full.Stopped || !Valid(full)) return step;
                step = 217;
                if (timer.Elapsed > TimeSpan.FromSeconds(90)) return step;
            }
            long modelAllocated = GC.GetAllocatedBytesForCurrentThread() - baseline;
            timer.Stop();
            step = 218;
            if (full.Started != FullSize || full.Completed != FullSize || full.Active != 0 ||
                full.Remaining != 0 || full.Retries > FullSize || full.TimeoutEvents > 2 * FullSize) return step;
            step = 219;
            if (full.Recent().Length != 100) return step;
            var recentTest = new VirtualSimulation(137, 1, 1000, 3, 27);
            recentTest.Advance(End, 10_000);
            var recent = recentTest.Recent();
            if (!recentTest.Finished || recent.Length != 100) return step;
            for (int i = 0; i < recent.Length; ++i)
            {
                if (recent[i].Number != 137 - i || recent[i].Retries != 3 ||
                    recent[i].ElapsedMs < 4000 || recent[i].Outcome != "超时") return step;
            }
            recent[0] = default;
            if (recentTest.Recent()[0].Number != 137) return step;

            // Allocation deltas are for this synchronous test thread, not peak process RAM.
            Summary = FormattableString.Invariant($"rows={io.Rows} bytes={io.Bytes} write_ms={io.WriteMs} read_check_ms={io.ReadMs} io_thread_allocated_bytes={ioAllocated} virtual_completed={full.Completed} virtual_slots={full.Concurrency} virtual_elapsed_ms={full.NowMs} model_wall_ms={timer.ElapsedMilliseconds} model_thread_allocated_bytes={modelAllocated} retries={full.Retries} timeout_events={full.TimeoutEvents} final_timeouts={full.TimedOut}");
            return 0;
        }
        catch (Exception) { return step; }
    }

    private static (int, int, int, int, int, int, int, int) Outcomes(VirtualSimulation s) =>
        (s.Correct, s.Incorrect, s.Inactive, s.Locked, s.TwoFactor, s.Missing, s.TimedOut, s.Other);

    private static bool Valid(VirtualSimulation s) =>
        s.Started >= s.Completed && s.Started <= s.Total && s.Completed >= 0 &&
        s.Remaining == s.Total - s.Completed && s.Active >= 0 && s.Active <= s.Concurrency &&
        s.Active == s.Preparing + s.Headers + s.Waiting + s.Backoff &&
        s.Preparing >= 0 && s.Headers >= 0 && s.Waiting >= 0 && s.Backoff >= 0 &&
        (s.Stopped ? s.Active == 0 : s.Started == s.Completed + s.Active) &&
        s.Finished == (s.Completed == s.Total) && s.TimeoutEvents >= s.TimedOut &&
        s.Completed == s.Correct + s.Incorrect + s.Inactive + s.Locked +
            s.TwoFactor + s.Missing + s.TimedOut + s.Other;
}
