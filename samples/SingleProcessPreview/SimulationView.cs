namespace SingleProcessPreview;

// Both surfaces read one immutable set of anonymous counters. No file paths, input,
// samples, history, per-row data or commands cross this boundary.
internal sealed record SimulationView(
    string Status, int Total, int Completed, int Remaining, double Rate, int Correct,
    int Incorrect, int Inactive, int Locked, int TwoFactor, int Missing, int TimedOut,
    int Other, int Active, int Concurrency, int Preparing, int Headers, int Waiting,
    int Backoff, int Retries, int TimeoutEvents, long ElapsedMs)
{
    public int Committed { get; init; }
    public int Unavailable503Events { get; init; }
    public int IngressFaultEvents { get; init; }
    public int Final503Rows { get; init; }
    public int FinalIngressFaultRows { get; init; }
    public int HeadersRenewed { get; init; }
    public int DevicesRetired { get; init; }
    public int Pending => Completed - Committed;

    private static readonly SimulationView Empty = new("空闲", 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    private static SimulationView current = Empty;
    internal static SimulationView Current => Volatile.Read(ref current);
    internal static void Parsing() => Volatile.Write(ref current, Empty with { Status = "解析中" });
    internal static void Failed(SimulationView confirmed) => Publish(confirmed with
        { Status = "写入中断", Active = 0, Preparing = 0, Headers = 0, Waiting = 0, Backoff = 0, Rate = 0 });
    internal static void Clear() => Volatile.Write(ref current, Empty);

    internal static void Publish(SimulationView snapshot) => Volatile.Write(ref current, snapshot);

    internal static SimulationView Capture(VirtualSimulation run, string status, long committed, long activeMs)
    {
        if (committed < 0 || committed > run.Completed || ((status is "已完成" or "已终止" or "已暂停") && committed != run.Completed)) throw new InvalidDataException("已提交数与完成数不符。");
        return new SimulationView(status, run.Total, run.Completed, run.Remaining,
            status == "模拟中" ? run.ReturnedSpeed.Read() : 0, run.Correct, run.Incorrect, run.Inactive,
            run.Locked, run.TwoFactor, run.Missing, run.TimedOut, run.Other, run.Active, run.Concurrency,
            run.Preparing, run.Headers, run.Waiting, run.Backoff, run.Retries, run.TimeoutEvents, run.NowMs) { Committed = (int)committed, HeadersRenewed = run.HeadersRenewed, DevicesRetired = run.DevicesRetired,
                Unavailable503Events = run.Unavailable503Events, IngressFaultEvents = run.IngressFaultEvents,
                Final503Rows = run.Final503Rows, FinalIngressFaultRows = run.FinalIngressFaultRows };
    }
}
