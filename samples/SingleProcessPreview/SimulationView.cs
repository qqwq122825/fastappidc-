namespace SingleProcessPreview;

// Both surfaces read one immutable set of anonymous counters. No file paths, input,
// samples, history, per-row data or commands cross this boundary.
internal sealed record SimulationView(
    string Status, int Total, int Completed, int Remaining, double Rate, int Correct,
    int Incorrect, int Inactive, int Locked, int TwoFactor, int Missing, int TimedOut,
    int Other, int Active, int Concurrency, int Preparing, int Headers, int Waiting,
    int Backoff, int Retries, int TimeoutEvents, long ElapsedMs)
{
    private static readonly SimulationView Empty = new("空闲", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    private static SimulationView current = Empty;
    internal static SimulationView Current => Volatile.Read(ref current);
    internal static void Parsing() => Volatile.Write(ref current, Empty with { Status = "解析中" });
    internal static void Failed() => Volatile.Write(ref current, Empty with { Status = "写入中断" });
    internal static void Clear() => Volatile.Write(ref current, Empty);

    internal static void Publish(VirtualSimulation run, string state) =>
        Volatile.Write(ref current, new SimulationView(state, run.Total, run.Completed, run.Remaining,
            run.NowMs > 0 ? run.Completed * 1000d / run.NowMs : 0, run.Correct, run.Incorrect, run.Inactive,
            run.Locked, run.TwoFactor, run.Missing, run.TimedOut, run.Other, run.Active, run.Concurrency,
            run.Preparing, run.Headers, run.Waiting, run.Backoff, run.Retries, run.TimeoutEvents, run.NowMs));
}
