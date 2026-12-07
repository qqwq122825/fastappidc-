namespace SingleProcessPreview;

// One owner updates after each compute batch. Dashboard reads only between completed
// batch tasks; HTTP consumers read immutable snapshots. No per-row clocks or locks.
internal sealed class VerificationSpeed
{
    private const int WidthMs = 50, Slots = 20;
    private readonly long[] epochs = new long[Slots];
    private readonly int[] counts = new int[Slots];

    internal void Add(int completed) => Add(completed, Environment.TickCount64);
    internal int Read() => Read(Environment.TickCount64);
    internal void Add(int completed, long timeMs)
    {
        if (completed <= 0) return;
        long epoch = timeMs / WidthMs;
        int slot = (int)(epoch % Slots);
        if (epochs[slot] != epoch) { counts[slot] = 0; epochs[slot] = epoch; }
        counts[slot] += completed;
    }
    internal int Read(long timeMs)
    {
        long now = timeMs / WidthMs;
        int total = 0;
        for (int i = 0; i < Slots; i++)
        {
            long age = now - epochs[i];
            if ((ulong)age < Slots) total += counts[i];
        }
        return total;
    }
    internal static bool Check()
    {
        var speed = new VerificationSpeed();
        speed.Add(8, 30); speed.Add(2, 45); speed.Add(21, 520);
        if (speed.Read(999) != 31 || speed.Read(1000) != 21 || speed.Read(1500) != 0) return false;
        speed.Add(6, 2020); speed.Add(14, 2030);
        return speed.Read(2050) == 20 && speed.Read(4500) == 0;
    }
}
