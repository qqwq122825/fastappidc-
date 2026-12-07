using System;
using System.Collections.Generic;

namespace SingleProcessPreview;

internal readonly record struct SimulatedResult(int Number, string Outcome, int Retries, long ElapsedMs)
{
    public string Reason { get; init; } = "";
    public int DeviceLabel { get; init; }
    public int DeviceUseCount { get; init; }
    public int TimeoutCount { get; init; }
    public int Unavailable503Count { get; init; }
    public int IngressFaultCount { get; init; }
    public bool Final503 { get; init; }
    public bool FinalIngressFault { get; init; }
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
    private readonly (int Number, long Start, int Display, int Uses, int Timeouts, int Unavailable, int Ingress)[] labels;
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
        labels = new (int Number, long Start, int Display, int Uses, int Timeouts, int Unavailable, int Ingress)[Started];
        coupons = new (int Remaining, bool EverAcquired)[Started];
        frames = new PriorityQueue<Frame, long>(Started);
        for (int i = 0; i < Started; i++)
        {
            labels[i] = (i + 1, 0, i + 1, 0, 0, 0, 0);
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
    internal int Unavailable503Events { get; private set; }
    internal int IngressFaultEvents { get; private set; }
    internal int Final503Rows { get; private set; }
    internal int FinalIngressFaultRows { get; private set; }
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
        // Split the existing 5% transient sample into two fictional causes.
        // A timed-out frame never makes this draw. No response or network exists.
        int sample = frame.Expires ? 100 : random.Next(100);
        bool unavailable = sample < 4;
        bool ingress = sample == 4;
        bool transient = unavailable || ingress;
        if (unavailable) { Unavailable503Events++; labels[frame.Slot].Unavailable++; }
        if (ingress) { IngressFaultEvents++; labels[frame.Slot].Ingress++; }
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
        if (unavailable) Final503Rows++;
        if (ingress) FinalIngressFaultRows++;
        var label = labels[frame.Slot];
        label.Uses++;
        var row = new SimulatedResult(label.Number, Outcomes[category], frame.Attempt, NowMs - label.Start)
        {
            DeviceLabel = label.Display,
            DeviceUseCount = label.Uses,
            Unavailable503Count = label.Unavailable,
            IngressFaultCount = label.Ingress,
            Final503 = unavailable,
            FinalIngressFault = ingress,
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
                _ when unavailable => "模拟 503 服务不可用",
                _ when ingress => "模拟入口故障（无响应）",
                _ => "模拟未知结果"
            }
        };
        recent[counts[0]++ % Window] = row;
        recent[category * Window + counts[category]++ % Window] = row;
        if (output is not null)
            output[written++] = new StoredOutcome(row.Number, category, row.Retries, checked((int)row.ElapsedMs))
            {
                DeviceLabel = row.DeviceLabel, DeviceUseCount = row.DeviceUseCount, TimeoutCount = row.TimeoutCount,
                Unavailable503Count = row.Unavailable503Count, Final503 = row.Final503,
                IngressFaultCount = row.IngressFaultCount, FinalIngressFault = row.FinalIngressFault
            };

        // Only terminal rows advance the configured device-use counter. A spare
        // number is never minted for a slot that has no more rows to show.
        bool rotate = label.Uses == DeviceUses;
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
        labels[frame.Slot] = (Started, NowMs, label.Display, label.Uses, 0, 0, 0);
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

// Deterministic offline checks. Only one simulated wait pending for each slot.
// No sleeps or injected I/O callbacks are needed to place a fault at a boundary.
internal static class VirtualFaultChecks
{
    internal static bool Check()
    {
        // seed, retry limit, deadline, expected per-row counts and final category.
        // Seed 35 recovers to a normal result with 1 retry; seed 49 instead times
        // out on the second attempt. Both should retain the first virtual 503.
        foreach (var (seed, limit, deadline, retried, timeouts, unavailable, ingress, finalU, finalI, category) in new[]
        {
            (35, 0, 6000, 0, 0, 1, 0, true, false, 8),
            (96, 0, 6000, 0, 0, 0, 1, false, true, 8),
            (35, 1, 6000, 1, 0, 1, 0, false, false, 1),
            (96, 1, 6000, 1, 0, 0, 1, false, false, 3),
            (152, 1, 6000, 1, 0, 2, 0, true, false, 8),
            (13233, 1, 6000, 1, 0, 0, 2, false, true, 8),
            (527, 1, 6000, 1, 0, 1, 1, true, false, 8),
            (1239, 1, 6000, 1, 0, 1, 1, false, true, 8),
            (49, 1, 3400, 1, 1, 1, 0, false, false, 7),
            (35, 3, 1000, 3, 4, 0, 0, false, false, 7)
        })
        {
            var m = new VirtualSimulation(1, 1, deadline, limit, seed, deviceUses: 1);
            var buffer = new StoredOutcome[1];
            int writes = 0;
            for (int n = 0; n < 40 && !m.Finished; n++)
            {
                writes += m.AdvanceBatch(long.MaxValue, 1, buffer);
                if (writes != m.Completed || m.DevicesRetired != m.Completed || m.GeneratedLabels != 0) return false;
            }
            if (!m.Finished || writes != 1 || m.AdvanceBatch(long.MaxValue, 1000, buffer) != 0) return false;
            var value = buffer[0];
            var row = m.Recent()[0];
            if (value.Number != 1 || value.Category != category || value.Retries != retried ||
                value.TimeoutCount != timeouts || value.Unavailable503Count != unavailable ||
                value.IngressFaultCount != ingress || value.Final503 != finalU || value.FinalIngressFault != finalI ||
                value.DeviceLabel != 1 || value.DeviceUseCount != 1 || m.HeaderAttempts != retried + 1 ||
                m.TimeoutEvents != timeouts || m.Unavailable503Events != unavailable || m.IngressFaultEvents != ingress ||
                m.Final503Rows != (finalU ? 1 : 0) || m.FinalIngressFaultRows != (finalI ? 1 : 0) ||
                m.Recent(category).Length != 1 || row.TimeoutCount != timeouts || row.Unavailable503Count != unavailable ||
                row.IngressFaultCount != ingress || row.Final503 != finalU || row.FinalIngressFault != finalI ||
                row.DeviceUseCount != 1 || row.DeviceLabel != 1) return false;
        }

        // A small interleaved replay checks that repeat attempts cannot create
        // duplicate terminal rows or carry fault counters into the next number.
        var model = new VirtualSimulation(97, 3, 4000, 2, 764, deviceUses: 2);
        var batch = new StoredOutcome[7];
        var seen = new bool[98];
        var lastUse = new Dictionary<int, int>();
        int total = 0, u = 0, i = 0, t = 0, fu = 0, fi = 0;
        for (int step = 0; !model.Finished && step < 5000; step++)
        {
            int count = model.AdvanceBatch(long.MaxValue, 4, batch);
            for (int n = 0; n < count; n++)
            {
                var r = batch[n];
                if (r.Number is < 1 or > 97 || seen[r.Number]) return false;
                seen[r.Number] = true;
                bool failed = r.Category == 7 || r.Final503 || r.FinalIngressFault;
                if (r.TimeoutCount + r.Unavailable503Count + r.IngressFaultCount != r.Retries + (failed ? 1 : 0) ||
                    (r.Final503 && (r.FinalIngressFault || r.Unavailable503Count == 0 || r.Category != 8)) ||
                    (r.FinalIngressFault && (r.IngressFaultCount == 0 || r.Category != 8))) return false;
                lastUse.TryGetValue(r.DeviceLabel, out int before);
                if (r.DeviceUseCount != before + 1 || r.DeviceUseCount > 2) return false;
                lastUse[r.DeviceLabel] = r.DeviceUseCount;
                total++;
                u += r.Unavailable503Count; i += r.IngressFaultCount; t += r.TimeoutCount;
                if (r.Final503) fu++;
                if (r.FinalIngressFault) fi++;
            }
        }
        return total == 97 && total == model.Completed && t == model.TimeoutEvents &&
            u == model.Unavailable503Events && i == model.IngressFaultEvents &&
            fu == model.Final503Rows && fi == model.FinalIngressFaultRows;
    }
}
