using System.Collections.Immutable;
using SingleProcessPreview.Contracts;

namespace Node.Ui.Facade;

/// <summary>
/// 领号闸门。所有判定共用同一个 <see cref="sync"/>：TryClaim / Acknowledge / Pause /
/// Resume / Stop / TryConclude 是同一线性化边界。临界区内只改计数器、行号与状态位，
/// 没有等待、日志、文件或数据库调用。
/// 前冲窗口按“最后已领行号 − 已持久确认的连续前缀”计算，涵盖在飞与已交接两部分；
/// 只有 Acknowledge 开窗，交接不开窗。
/// </summary>
internal sealed class AdmissionGate : IAdmissionGate
{
    private enum ClaimState : byte { Claimed, Concluded, Stopped }

    private sealed class ClaimInfo
    {
        internal ClaimState State;
        internal int WorkerId;
    }

    private readonly object sync = new();
    private readonly Guid runId;
    private long total;
    private readonly int maxUnacknowledged;
    private readonly Dictionary<long, ClaimInfo> claims = [];
    private readonly Dictionary<int, long> workerGeneration = [];
    private long next = 1;
    private long lastClaimed;
    private long acknowledged;
    private long generation;
    private bool paused;
    private bool stopped;
    private StopBoundary? boundary;
    private long concludedCount;

    internal AdmissionGate(Guid runId, long total, int maxUnacknowledged)
    {
        if (total < 0) throw new ArgumentOutOfRangeException(nameof(total));
        if (maxUnacknowledged < 1) throw new ArgumentOutOfRangeException(nameof(maxUnacknowledged));
        this.runId = runId;
        this.total = total;
        this.maxUnacknowledged = maxUnacknowledged;
    }

    public Guid RunId => runId;
    public int MaxUnacknowledged => maxUnacknowledged;

    /// <summary>行数统计完成后设定；此前闸门不发放序号。</summary>
    internal void SetTotal(long value)
    {
        lock (sync) total = value < 0 ? 0 : value;
    }

    internal long AcknowledgedPrefix { get { lock (sync) return acknowledged; } }
    internal long LastClaimed { get { lock (sync) return lastClaimed; } }
    internal long ConcludedCount { get { lock (sync) return concludedCount; } }
    internal bool IsStopped { get { lock (sync) return stopped; } }
    internal bool IsPaused { get { lock (sync) return paused; } }
    internal long Generation { get { lock (sync) return generation; } }

    /// <summary>Worker 侧领取当前的准备代次，用于在暂停/等待后强制重新就绪。</summary>
    internal long IssueGeneration() { lock (sync) return generation; }

    public AdmissionDecision TryClaim(WorkerReadiness readiness, out RowClaim claim)
    {
        claim = default;
        lock (sync)
        {
            if (stopped) return AdmissionDecision.Stopped;
            if (readiness.RunId != runId) return AdmissionDecision.NotReady;
            // 代次落后说明报告来自暂停/等待之前的快照。
            if (workerGeneration.TryGetValue(readiness.WorkerId, out var seen) && readiness.Generation < seen)
                return AdmissionDecision.NotReady;
            if (paused) return AdmissionDecision.Paused;
            if (readiness.Step != PreparationStep.Ready) return AdmissionDecision.NotReady;
            if (next > total) return AdmissionDecision.Exhausted;
            if (next - 1 - acknowledged >= maxUnacknowledged) return AdmissionDecision.WindowFull;

            claim = new RowClaim(runId, next, readiness.WorkerId);
            claims[next] = new ClaimInfo { State = ClaimState.Claimed, WorkerId = readiness.WorkerId };
            lastClaimed = next;
            workerGeneration[readiness.WorkerId] = readiness.Generation;
            next++;
            return AdmissionDecision.Claimed;
        }
    }

    public void Acknowledge(OrderedAcknowledgement acknowledgement)
    {
        lock (sync)
        {
            if (acknowledgement.RunId != runId)
                throw new InvalidOperationException("确认来自其他任务。");
            if (acknowledgement.ThroughNumber > lastClaimed)
                throw new InvalidOperationException("确认前缀超过已发放序号。");
            // 重放或更旧的确认无害；只接受前进。
            if (acknowledgement.ThroughNumber > acknowledged) acknowledged = acknowledgement.ThroughNumber;
        }
    }

    public void Pause()
    {
        lock (sync)
        {
            if (stopped) return;
            paused = true;
            generation++;
            workerGeneration.Clear();
        }
    }

    public void Resume()
    {
        lock (sync)
        {
            if (stopped) return;
            paused = false;
            generation++;
            workerGeneration.Clear();
        }
    }

    public bool TryConclude(RowClaim claim, byte category, out ClassifiedRow? result)
    {
        result = null;
        lock (sync)
        {
            if (stopped) return false;
            if (claim.RunId != runId) return false;
            if (!claims.TryGetValue(claim.Number, out var info) || info.State != ClaimState.Claimed) return false;
            info.State = ClaimState.Concluded;
            concludedCount++;
            result = new ClassifiedRow(claim, category);
            return true;
        }
    }

    public StopBoundary Stop()
    {
        lock (sync)
        {
            if (boundary is not null) return boundary;
            stopped = true;
            var placeholders = ImmutableArray.CreateBuilder<StoppedWithoutResult>();
            foreach (var number in claims.Keys.Order())
            {
                var info = claims[number];
                if (info.State != ClaimState.Claimed) continue;
                info.State = ClaimState.Stopped;
                placeholders.Add(new StoppedWithoutResult(new RowClaim(runId, number, info.WorkerId)));
            }
            boundary = new StopBoundary(lastClaimed, placeholders.ToImmutable());
            return boundary;
        }
    }

    /// <summary>停止兜底：已领取但未解决的行统一转占位，已被封口的结果不受影响。</summary>
    internal bool TryMarkAbandoned(RowClaim claim)
    {
        lock (sync)
        {
            if (!claims.TryGetValue(claim.Number, out var info) || info.State != ClaimState.Claimed) return false;
            info.State = ClaimState.Stopped;
            return true;
        }
    }
}
