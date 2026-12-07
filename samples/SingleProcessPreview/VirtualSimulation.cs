using System;
using System.Collections.Generic;

namespace SingleProcessPreview;

internal readonly record struct SimulatedResult(int Number, string Outcome, int Retries, long ElapsedMs);

// Single-owner animation of anonymous numbers. All times are virtual milliseconds.
// The only input is a set of numeric parameters. There is no per-row payload,
// I/O, wall clock, asynchronous work or operation that can be supplied by a caller.
internal sealed class VirtualSimulation
{
    private enum Stage : byte { Preparing, Headers, Waiting, Backoff }
    private readonly record struct Frame(Stage Stage, byte Slot, byte Attempt, bool Expires = false);

    // One upcoming animation frame per visible slot, even for ten million numbers.
    private readonly PriorityQueue<Frame, long> frames;
    private readonly (int Number, long Start)[] labels;
    private readonly SimulatedResult[] recent = new SimulatedResult[100];
    private readonly Random random;
    private readonly int timeoutMs;
    private readonly int maxRetries;

    internal VirtualSimulation(int total, int concurrency, int timeoutMs, int maxRetries, int seed)
    {
        if (total is < 1 or > 10_000_000) throw new ArgumentOutOfRangeException(nameof(total));
        if (concurrency is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(concurrency));
        if (timeoutMs is < 1000 or > 6000) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        if (maxRetries is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(maxRetries));

        Total = total;
        Concurrency = concurrency;
        this.timeoutMs = timeoutMs;
        this.maxRetries = maxRetries;
        random = new Random(seed);
        Started = Preparing = Math.Min(total, concurrency);
        labels = new (int Number, long Start)[Started];
        frames = new PriorityQueue<Frame, long>(Started);
        for (int i = 0; i < Started; i++)
        {
            labels[i] = (i + 1, 0);
            frames.Enqueue(new Frame(Stage.Preparing, (byte)i, 0), random.Next(80, 301));
        }
    }

    internal int Total { get; }
    internal int Concurrency { get; }
    internal int Started { get; private set; }
    internal int Active => frames.Count;
    internal int Preparing { get; private set; }
    internal int Headers { get; private set; }
    internal int Waiting { get; private set; }
    internal int Backoff { get; private set; }
    internal int Completed { get; private set; }
    internal int Remaining => Total - Completed;
    internal int Correct { get; private set; }
    internal int Incorrect { get; private set; }
    internal int Inactive { get; private set; }
    internal int Locked { get; private set; }
    internal int TwoFactor { get; private set; }
    internal int Missing { get; private set; }
    internal int TimedOut { get; private set; }
    internal int Other { get; private set; }
    internal int Retries { get; private set; }
    internal int TimeoutEvents { get; private set; }
    internal long NowMs { get; private set; }
    internal bool Finished => Completed == Total;
    internal bool Stopped { get; private set; }

    // Process a bounded number of frames. Never report a later time than a pending
    // frame. A caller can repeat its absolute target to continue a large time jump.
    internal void Advance(long targetMs, int eventBudget)
    {
        if (Stopped || Finished || targetMs < NowMs || eventBudget <= 0) return;
        while (eventBudget-- > 0 && frames.TryPeek(out Frame frame, out long due) && due <= targetMs)
        {
            NowMs = due;
            switch (frame.Stage)
            {
                case Stage.Preparing:
                    Preparing--;
                    Headers++;
                    frames.DequeueEnqueue(new Frame(Stage.Headers, frame.Slot, frame.Attempt), due + random.Next(40, 181));
                    break;
                case Stage.Headers:
                    Headers--;
                    Waiting++;
                    int duration = random.Next(3000, 5001);
                    frames.DequeueEnqueue(new Frame(Stage.Waiting, frame.Slot, frame.Attempt, duration > timeoutMs),
                        due + Math.Min(duration, timeoutMs));
                    break;
                case Stage.Waiting:
                    Waiting--;
                    EndWait(frame);
                    break;
                case Stage.Backoff:
                    Backoff--;
                    Retries++;
                    Headers++;
                    frames.DequeueEnqueue(new Frame(Stage.Headers, frame.Slot, frame.Attempt), due + random.Next(40, 181));
                    break;
            }
        }
        if (frames.TryPeek(out _, out long next) && next > targetMs) NowMs = targetMs;
    }

    private void EndWait(Frame frame)
    {
        if (frame.Expires) TimeoutEvents++;
        // A small fraction of non-expired frames also show a transient error.
        bool transient = !frame.Expires && random.Next(100) < 5;
        if ((frame.Expires || transient) && frame.Attempt < maxRetries)
        {
            Backoff++;
            frames.DequeueEnqueue(new Frame(Stage.Backoff, frame.Slot, (byte)(frame.Attempt + 1)),
                NowMs + random.Next(150, 751));
            return;
        }

        // Each virtual number contributes exactly one terminal result.
        string outcome;
        if (frame.Expires) { TimedOut++; outcome = "超时"; }
        else if (transient) { Other++; outcome = "其他"; }
        else
        {
            switch (random.Next(100))
            {
                case < 18: Correct++; outcome = "密码正确"; break;
                case < 55: Incorrect++; outcome = "密码错误"; break;
                case < 64: Inactive++; outcome = "未激活"; break;
                case < 72: Locked++; outcome = "锁定"; break;
                case < 80: TwoFactor++; outcome = "双重验证"; break;
                case < 96: Missing++; outcome = "不存在"; break;
                default: Other++; outcome = "其他"; break;
            }
        }
        var label = labels[frame.Slot];
        recent[Completed % recent.Length] = new SimulatedResult(label.Number, outcome,
            frame.Attempt, NowMs - label.Start);
        Completed++;
        if (Started == Total)
        {
            frames.Dequeue();
            return;
        }
        Started++;
        Preparing++;
        labels[frame.Slot] = (Started, NowMs);
        frames.DequeueEnqueue(new Frame(Stage.Preparing, frame.Slot, 0), NowMs + random.Next(80, 301));
    }

    // Only the UI's bounded snapshot is copied. No completed row is retained beyond this window.
    internal SimulatedResult[] Recent()
    {
        int count = Math.Min(Completed, recent.Length);
        if (count == 0) return Array.Empty<SimulatedResult>();
        var result = new SimulatedResult[count];
        for (int i = 0; i < count; i++)
            result[i] = recent[(Completed - 1 - i) % recent.Length];
        return result;
    }

    internal void Stop()
    {
        if (Stopped || Finished) return;
        Stopped = true;
        frames.Clear();
        Preparing = Headers = Waiting = Backoff = 0;
    }
}
