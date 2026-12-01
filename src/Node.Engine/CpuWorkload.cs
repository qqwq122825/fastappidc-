using System.Collections.Concurrent;
using System.Diagnostics;
using Node.Contracts;

namespace Node.Engine;

/// <summary>Bounded, purely local CPU diagnostic; never sends a network request.</summary>
public static class CpuWorkload
{
    public static CpuResult CountPrimes(CpuRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Limit is < 2 or > 10_000_000)
            throw new ArgumentOutOfRangeException(nameof(request.Limit), "Limit must be 2..10000000.");
        if (request.Degree < 1 || request.Degree > Environment.ProcessorCount)
            throw new ArgumentOutOfRangeException(nameof(request.Degree), "Degree must be 1..ProcessorCount.");

        token.ThrowIfCancellationRequested();
        var watch = Stopwatch.StartNew();
        var workers = new ConcurrentDictionary<int, byte>();
        long total = 1; // 2 is the only even prime.
        var options = new ParallelOptions { MaxDegreeOfParallelism = request.Degree, CancellationToken = token };
        if (request.Limit >= 3)
        {
            // Work-stealing partitions avoid a dedicated thread per work item.
            var ranges = Partitioner.Create(0, (request.Limit - 1) / 2, 4096);
            Parallel.ForEach(ranges, options, () => 0L, (range, _, local) =>
            {
                workers.TryAdd(Environment.CurrentManagedThreadId, 0);
                for (var i = range.Item1; i < range.Item2; i++)
                {
                    if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                    var n = 3 + 2 * i;
                    if (IsPrime(n)) local++;
                }
                return local;
            }, local => Interlocked.Add(ref total, local));
        }
        token.ThrowIfCancellationRequested();
        watch.Stop();
        return new CpuResult
        {
            ProcessorCount = Environment.ProcessorCount,
            Degree = request.Degree,
            ObservedWorkers = workers.Count,
            PrimeCount = total,
            ElapsedMs = watch.ElapsedMilliseconds
        };
    }

    private static bool IsPrime(int n)
    {
        for (var divisor = 3; divisor * divisor <= n; divisor += 2)
            if (n % divisor == 0) return false;
        return true;
    }
}
