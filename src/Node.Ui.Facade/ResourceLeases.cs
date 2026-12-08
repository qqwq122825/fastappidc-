using SingleProcessPreview.Contracts;

namespace Node.Ui.Facade;

/// <summary>
/// 设备租约的离线实现。一个设备可跨多行服务；用途计量、冷却与三种退出分开计数。
/// 所有状态改动都在极短临界区内完成，临界区内没有等待。
/// </summary>
internal sealed class SimulatedDeviceLease : IDeviceLease
{
    private readonly object sync = new();
    private readonly SimulatedDevicePool pool;
    private readonly int limit;
    private readonly long cooldownMs;
    private int used;
    private long cooldownUntil;
    private LeaseExitKind? exit;
    private bool openUse;
    private long openRow;

    internal SimulatedDeviceLease(SimulatedDevicePool pool, int label, int limit, long cooldownMs)
    {
        this.pool = pool;
        Label = label;
        this.limit = limit;
        this.cooldownMs = cooldownMs;
    }

    public int Label { get; }
    public int Used { get { lock (sync) return used; } }
    public int Limit { get { lock (sync) return limit; } }
    public long CooldownUntilMs { get { lock (sync) return cooldownUntil; } }
    public LeaseExitKind? ExitKind { get { lock (sync) return exit; } }
    internal bool InOpenUse { get { lock (sync) return openUse; } }

    public bool CanUse(long nowMs)
    {
        lock (sync)
        {
            if (exit is not null) return false;
            if (openUse) return false;
            if (nowMs < cooldownUntil) return false;
            return used < limit;
        }
    }

    public void BeginUse(RowClaim claim)
    {
        lock (sync)
        {
            if (exit is not null) throw new InvalidOperationException("设备已退出。");
            if (openUse) throw new InvalidOperationException("同一设备已有未结束的使用。");
            openUse = true;
            openRow = claim.Number;
        }
    }

    public void CompleteUse(RowDelivery delivery, HandoffReceipt receipt)
    {
        lock (sync)
        {
            if (!openUse || openRow != receipt.Number) throw new InvalidOperationException("使用与交接不匹配。");
            openUse = false;
            openRow = 0;
            // 停止占位不消耗用途；业务结论消耗一次。
            if (delivery is ClassifiedRow) used++;
            if (used >= limit && exit is null)
            {
                exit = LeaseExitKind.Retire;
                pool.Publish(this, LeaseExitKind.Retire);
                return;
            }
            cooldownUntil = 0;
        }
    }

    public void Invalidate()
    {
        lock (sync)
        {
            if (exit is not null) return;
            exit = LeaseExitKind.Invalidate;
        }
        pool.Publish(this, LeaseExitKind.Invalidate);
    }

    internal void Discard()
    {
        lock (sync)
        {
            if (exit is not null) return;
            exit = LeaseExitKind.Discard;
            openUse = false;
        }
        pool.Publish(this, LeaseExitKind.Discard);
    }

    internal bool Exit(LeaseExitKind kind)
    {
        lock (sync)
        {
            if (exit is not null) return false;
            exit = kind;
        }
        pool.Publish(this, kind);
        return true;
    }
}

/// <summary>离线设备池：固定数量的本地标签，租约在池与 Worker 之间流转。</summary>
internal sealed class SimulatedDevicePool : IDeviceRegistrar
{
    private readonly object sync = new();
    private readonly List<SimulatedDeviceLease> idle = [];
    private readonly HashSet<int> leased = [];
    private readonly int limit;
    private readonly long cooldownMs;
    private readonly int capacity;
    private int lastLabel;
    private long retired, discarded, invalidated;

    internal SimulatedDevicePool(int count, int usesPerDevice, long cooldownMs)
    {
        limit = Math.Max(1, usesPerDevice);
        this.cooldownMs = Math.Max(0, cooldownMs);
        capacity = Math.Max(1, count);
        for (var i = 1; i <= capacity; i++) idle.Add(new SimulatedDeviceLease(this, ++lastLabel, limit, this.cooldownMs));
    }

    public LeaseExitCounts ExitCounts { get { lock (sync) return new(retired, discarded, invalidated); } }
    internal int PoolSize { get { lock (sync) return idle.Count + leased.Count; } }
    internal int IdleCount { get { lock (sync) return idle.Count; } }
    internal int LeasedCount { get { lock (sync) return leased.Count; } }

    public IDeviceLease? TryRent(int workerId, long nowMs)
    {
        lock (sync)
        {
            for (var i = 0; i < idle.Count; i++)
            {
                var candidate = idle[i];
                if (!candidate.CanUse(nowMs)) continue;
                idle.RemoveAt(i);
                leased.Add(candidate.Label);
                return candidate;
            }
            return null;
        }
    }

    public SimulatedPreparation Prepare(IDeviceLease lease, long nowMs)
    {
        if (lease is not SimulatedDeviceLease device) throw new ArgumentException("设备不属于本池。", nameof(lease));
        if (device.ExitKind is not null) return SimulatedPreparation.Discarded;
        return device.CanUse(nowMs) ? SimulatedPreparation.Ready : SimulatedPreparation.Pending;
    }

    internal void Release(IDeviceLease lease)
    {
        if (lease is not SimulatedDeviceLease device) return;
        lock (sync)
        {
            leased.Remove(device.Label);
            if (device.ExitKind is null && device.Used < device.Limit) idle.Add(device);
        }
    }

    internal void Publish(SimulatedDeviceLease device, LeaseExitKind kind)
    {
        lock (sync)
        {
            leased.Remove(device.Label);
            switch (kind)
            {
                case LeaseExitKind.Retire: retired++; break;
                case LeaseExitKind.Discard: discarded++; break;
                default: invalidated++; break;
            }
            // 退出后补充一个本地标签，保持池容量；真实实现这里是重新注册设备的成本点。
            if (idle.Count + leased.Count < capacity)
                idle.Add(new SimulatedDeviceLease(this, ++lastLabel, limit, cooldownMs));
        }
    }
}

/// <summary>公共头预算：按用途计量，用尽后为同一设备开新一轮预算。</summary>
internal sealed class SimulatedHeaderBudget : IHeaderBudget
{
    private readonly object sync = new();
    private int used;
    private int limit;

    internal SimulatedHeaderBudget(int deviceLabel, int initialLimit)
    {
        DeviceLabel = deviceLabel;
        limit = Math.Max(1, initialLimit);
    }

    public int DeviceLabel { get; }
    public int Used { get { lock (sync) return used; } }
    public int Limit { get { lock (sync) return limit; } }

    public bool Prepare(long nowMs)
    {
        lock (sync)
        {
            if (used < limit) return true;
            used = 0;
            return true;
        }
    }

    public void BeginAttempt() { lock (sync) used++; }
}

/// <summary>入口租约：发放即带固定 TTL；补池点之后不再接新分配，硬过期后连持有者也不可用。</summary>
internal sealed class SimulatedProxyLease : IProxyLease
{
    internal SimulatedProxyLease(int label, long issuedAtMs, long ttlMs, long refillAtMs)
    {
        Label = label;
        IssuedAtMs = issuedAtMs;
        RefillAtMs = refillAtMs;
        ExpiresAtMs = issuedAtMs + ttlMs;
    }

    public int Label { get; }
    public long IssuedAtMs { get; }
    public long RefillAtMs { get; }
    public long ExpiresAtMs { get; }

    public bool CanAssign(long nowMs) => nowMs < RefillAtMs;
    public bool CanUse(long nowMs) => nowMs < ExpiresAtMs;
}

/// <summary>入口池：维护目标数量、补池点与轮换计数。</summary>
internal sealed class SimulatedEntryPool
{
    private readonly object sync = new();
    private readonly int target;
    private readonly long ttlMs;
    private readonly long refillAtMs;
    private int issued;
    private long rotations;
    private long refills;
    private int draining;

    internal SimulatedEntryPool(int target, long ttlMs)
    {
        this.target = Math.Max(1, target);
        this.ttlMs = Math.Max(1000, ttlMs);
        refillAtMs = this.ttlMs - this.ttlMs / 6;
    }

    internal int Target => target;
    internal long Rotations { get { lock (sync) return rotations; } }
    internal long Refills { get { lock (sync) return refills; } }
    internal int Draining { get { lock (sync) return draining; } }

    internal SimulatedProxyLease Issue(long nowMs)
    {
        lock (sync)
        {
            issued++;
            if (issued > target) { rotations++; refills++; }
            return new SimulatedProxyLease(issued, nowMs, ttlMs, refillAtMs);
        }
    }

    internal void MarkDraining(int count) { lock (sync) draining = Math.Max(0, count); }
}
