using System;
using System.Collections.Generic;

namespace SingleProcessPreview;

internal readonly record struct SimulatedResult(int Number, string Outcome, int Retries, long ElapsedMs)
{
    public string Reason { get; init; } = "";
    public int DeviceLabel { get; init; }
    public int TimeoutCount { get; init; }
    public bool FromFixture { get; init; }
    public int RouteLabel => (DeviceLabel - 1) % 32 + 1;
}

// Single-owner animation of anonymous numbers. All times are virtual milliseconds.
// The only input is a set of numeric parameters. There is no per-row payload,
// I/O, wall clock, asynchronous work or operation that can be supplied by a caller.
internal sealed class VirtualSimulation
{
    private enum Stage : byte { Preparing, Headers, Waiting, Backoff }
    private readonly record struct Frame(Stage Stage, byte Slot, byte Attempt, bool Expires = false);

    // One upcoming animation frame per visible slot, even for ten million numbers.
    private readonly PriorityQueue<Frame, long> frames;
    // Numbers only. A device label is reused within one slot until its terminal-row quota.
    private readonly (int Number, long Start, int Display, int Uses, int Timeouts)[] labels;
    // Purely virtual per-slot header coupons. A cached one incurs no simulated pickup delay.
    // No header payload, identifier, credential, delegate or connection exists in this model.
    private readonly (int Remaining, bool EverAcquired)[] coupons;
    private const int Window = 100;
    private static readonly string[] Outcomes =
        ["全部", "密码正确", "密码错误", "未激活", "锁定", "双重验证", "不存在", "超时", "其他"];
    private readonly SimulatedResult[] recent = new SimulatedResult[9 * Window];
    private readonly int[] counts = new int[9];
    private readonly Random random;
    private readonly int timeoutMs;
    private readonly int maxRetries;

    internal VirtualSimulation(int total, int concurrency, int timeoutMs, int maxRetries, int seed,
        int headerUses = 5, int deviceUses = 29)
    {
        if (total is < 1 or > 10_000_000) throw new ArgumentOutOfRangeException(nameof(total));
        if (concurrency is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(concurrency));
        if (timeoutMs is < 1000 or > 6000) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        if (maxRetries is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(maxRetries));

        if (headerUses is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(headerUses));
        if (deviceUses is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(deviceUses));

        HeaderUses = headerUses;
        DeviceUses = deviceUses;
        Total = total;
        Concurrency = concurrency;
        this.timeoutMs = timeoutMs;
        this.maxRetries = maxRetries;
        random = new Random(seed);
        Started = Preparing = Math.Min(total, concurrency);
        FixtureLabels = Math.Min(16, Started);
        GeneratedLabels = Started - FixtureLabels;
        labels = new (int Number, long Start, int Display, int Uses, int Timeouts)[Started];
        coupons = new (int Remaining, bool EverAcquired)[Started];
        frames = new PriorityQueue<Frame, long>(Started);
        for (int i = 0; i < Started; i++)
        {
            labels[i] = (i + 1, 0, i + 1, 0, 0);
            frames.Enqueue(new Frame(Stage.Preparing, (byte)i, 0), random.Next(80, 301));
        }
    }

    internal VerificationSpeed ReturnedSpeed { get; } = new();
    internal int Total { get; }
    internal int Concurrency { get; }
    internal int Started { get; private set; }
    internal int Active => frames.Count;
    internal int Preparing { get; private set; }
    internal int Headers { get; private set; }
    internal int Waiting { get; private set; }
    internal int Backoff { get; private set; }
    internal int Completed => counts[0];
    internal int Remaining => Total - Completed;
    internal int Correct => counts[1];
    internal int Incorrect => counts[2];
    internal int Inactive => counts[3];
    internal int Locked => counts[4];
    internal int TwoFactor => counts[5];
    internal int Missing => counts[6];
    internal int TimedOut => counts[7];
    internal int Other => counts[8];
    internal int FixtureLabels { get; }
    internal int GeneratedLabels { get; private set; }
    internal int RetiredLabels { get; private set; }
    internal int DevicesRetired => RetiredLabels;
    internal int HeaderUses { get; }
    internal int DeviceUses { get; }
    internal int HeaderAttempts { get; private set; }
    internal int HeadersAcquired { get; private set; }
    internal int HeadersRenewed { get; private set; }
    internal int HeadersRetired { get; private set; }
    internal int Retries { get; private set; }
    internal int TimeoutEvents { get; private set; }
    internal long NowMs { get; private set; }
    internal bool Finished => Completed == Total;
    internal bool Stopped { get; private set; }

    // Process a bounded number of frames. Never report a later time than a pending
    // frame. A caller can repeat its absolute target to continue a large time jump.
    internal void Advance(long targetMs, int eventBudget)
        => AdvanceCore(targetMs, eventBudget, null);

    // Return only terminal numbers completed during this call, in completion order.
    // The caller owns and can immediately reuse the buffer. A full buffer pauses
    // the animation before processing another event, even at the same timestamp.
    internal int AdvanceBatch(long targetMs, int eventBudget, StoredOutcome[] output)
    {
        ArgumentNullException.ThrowIfNull(output);
        return output.Length == 0 ? 0 : AdvanceCore(targetMs, eventBudget, output);
    }

    private int AdvanceCore(long targetMs, int eventBudget, StoredOutcome[]? output)
    {
        if (Stopped || Finished || targetMs < NowMs || eventBudget <= 0) return 0;
        int written = 0;
        while (eventBudget-- > 0 && frames.TryPeek(out Frame frame, out long due) && due <= targetMs)
        {
            NowMs = due;
            switch (frame.Stage)
            {
                case Stage.Preparing:
                    Preparing--;
                    Headers++;
                    frames.DequeueEnqueue(new Frame(Stage.Headers, frame.Slot, frame.Attempt), due + HeaderDelay(frame.Slot));
                    break;
                case Stage.Headers:
                    SpendHeader(frame.Slot);
                    Headers--;
                    Waiting++;
                    int duration = random.Next(3000, 5001);
                    frames.DequeueEnqueue(new Frame(Stage.Waiting, frame.Slot, frame.Attempt, duration > timeoutMs),
                        due + Math.Min(duration, timeoutMs));
                    break;
                case Stage.Waiting:
                    Waiting--;
                    EndWait(frame, output, ref written);
                    if (output is not null && written == output.Length) return written;
                    break;
                case Stage.Backoff:
                    Backoff--;
                    Retries++;
                    Headers++;
                    frames.DequeueEnqueue(new Frame(Stage.Headers, frame.Slot, frame.Attempt), due + HeaderDelay(frame.Slot));
                    break;
            }
        }
        if (frames.TryPeek(out _, out long next) && next > targetMs) NowMs = targetMs;
        return written;
    }

    private int HeaderDelay(byte slot) => coupons[slot].Remaining == 0 ? random.Next(40, 181) : 0;

    private void SpendHeader(byte slot)
    {
        ref var coupon = ref coupons[slot];
        if (coupon.Remaining == 0)
        {
            HeadersAcquired++;
            if (coupon.EverAcquired) HeadersRenewed++;
            coupon.EverAcquired = true;
            coupon.Remaining = HeaderUses;
        }
        HeaderAttempts++;
        if (--coupon.Remaining == 0) HeadersRetired++;
    }

    private void EndWait(Frame frame, StoredOutcome[]? output, ref int written)
    {
        if (frame.Expires)
        {
            TimeoutEvents++;
            labels[frame.Slot].Timeouts++;
        }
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
        int category = frame.Expires ? 7 : transient ? 8 : random.Next(100) switch
        {
            < 18 => 1, < 55 => 2, < 64 => 3, < 72 => 4, < 80 => 5, < 96 => 6, _ => 8
        };
        var label = labels[frame.Slot];
        var row = new SimulatedResult(label.Number, Outcomes[category], frame.Attempt, NowMs - label.Start)
        {
            DeviceLabel = label.Display,
            TimeoutCount = label.Timeouts,
            FromFixture = label.Display <= FixtureLabels,
            Reason = category switch
            {
                1 => "模拟匹配",
                2 => "模拟不匹配",
                3 => "模拟未激活",
                4 => "模拟锁定",
                5 => "模拟需要双重验证",
                6 => "模拟记录不存在",
                7 => "模拟超时",
                _ when !transient => "模拟未知结果",
                _ => (label.Number % 3) switch
                {
                    0 => "模拟 SOCKS5 临时错误",
                    1 => "模拟连接异常",
                    _ => "随机临时错误"
                }
            }
        };
        recent[counts[0]++ % Window] = row;
        recent[category * Window + counts[category]++ % Window] = row;
        if (output is not null)
            output[written++] = new StoredOutcome(row.Number, category, row.Retries, checked((int)row.ElapsedMs));

        // Only terminal rows advance the configured device-use counter. A spare
        // number is never minted for a slot that has no more rows to show.
        bool rotate = ++label.Uses == DeviceUses;
        if (rotate) RetiredLabels++;
        if (Started == Total)
        {
            frames.Dequeue();
            return;
        }
        Started++;
        Preparing++;
        if (rotate)
        {
            label.Display = FixtureLabels + ++GeneratedLabels;
            label.Uses = 0;
        }
        labels[frame.Slot] = (Started, NowMs, label.Display, label.Uses, 0);
        frames.DequeueEnqueue(new Frame(Stage.Preparing, frame.Slot, 0), NowMs + random.Next(80, 301));
    }

    // One bounded ring for "all" and one for each independent outcome filter.
    internal SimulatedResult[] Recent() => Recent(0);

    internal SimulatedResult[] Recent(int filter)
    {
        if (filter is < 0 or > 8) throw new ArgumentOutOfRangeException(nameof(filter));
        int total = counts[filter];
        int count = Math.Min(total, Window);
        if (count == 0) return Array.Empty<SimulatedResult>();
        var result = new SimulatedResult[count];
        for (int i = 0; i < count; i++)
            result[i] = recent[filter * Window + (total - 1 - i) % Window];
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
