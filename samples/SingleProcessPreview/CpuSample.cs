using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace SingleProcessPreview;

internal readonly record struct CpuSampleResult(int Items, int Value, int Workers, long SerialMs, long ParallelMs);

// A fixed numerical exercise with no external inputs. Timings are machine-specific.
internal static class CpuSample
{
    private const int Limit = 1_000_000;
    private const int Expected = 78_498;
    private const int BlockSize = 4_096;
    private const int Blocks = (Limit + BlockSize - 1) / BlockSize;

    internal static CpuSampleResult Run(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int workers = Math.Clamp(Environment.ProcessorCount, 1, 8);
        var timer = Stopwatch.StartNew();
        int serial = 0;
        using (DebugTrace.Measure("cpu.serial", Limit))
        {
            for (int block = 0; block < Blocks; block++)
                serial += CountBlock(block, token);
        }
        long serialMs = timer.ElapsedMilliseconds;

        // Each block owns its result, so arithmetic needs no shared counter or lock.
        var counts = new int[Blocks];
        var options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token };
        timer.Restart();
        int parallel = 0;
        using (DebugTrace.Measure("cpu.parallel", Limit))
        {
            Parallel.For(0, Blocks, options, block => counts[block] = CountBlock(block, token));
            foreach (int count in counts) parallel += count;
        }
        long parallelMs = timer.ElapsedMilliseconds;
        token.ThrowIfCancellationRequested();

        if (serial != Expected || parallel != serial)
            throw new InvalidOperationException("素数计数校验失败。");
        return new CpuSampleResult(Limit, parallel, workers, serialMs, parallelMs);
    }

    private static int CountBlock(int block, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int start = 1 + block * BlockSize;
        int end = Math.Min(Limit, start + BlockSize - 1);
        int count = start <= 2 && end >= 2 ? 1 : 0;
        for (int n = Math.Max(3, start | 1); n <= end; n += 2)
        {
            if ((n & 255) == 1) token.ThrowIfCancellationRequested();
            bool prime = true;
            for (int divisor = 3; divisor * divisor <= n; divisor += 2)
            {
                if (n % divisor != 0) continue;
                prime = false;
                break;
            }
            if (prime) count++;
        }
        return count;
    }

    internal static int SelfTest(out string summary)
    {
        summary = "";
        int step = 430;
        try
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { Run(cancelled.Token); return step; }
            catch (OperationCanceledException e) when (e.CancellationToken == cancelled.Token) { }

            step = 431;
            var sample = Run(CancellationToken.None);
            if (sample.Items != Limit || sample.Value != Expected ||
                sample.Workers != Math.Clamp(Environment.ProcessorCount, 1, 8) ||
                sample.SerialMs < 0 || sample.ParallelMs < 0) return step;
            summary = FormattableString.Invariant($"cpu_numbers={sample.Items} cpu_primes={sample.Value} cpu_worker_limit={sample.Workers} cpu_serial_ms={sample.SerialMs} cpu_parallel_ms={sample.ParallelMs}");
            return 0;
        }
        catch (Exception) { return step; }
    }
}
