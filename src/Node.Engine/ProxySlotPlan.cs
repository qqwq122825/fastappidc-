namespace Node.Engine;

/// <summary>Assign async worker slots, not unique IPs. Never waits for more entries.</summary>
public sealed class ProxySlotPlan
{
    public int Concurrency { get; }
    public int NodeCount { get; }
    public int ActiveNodes => Math.Min(Concurrency, NodeCount);
    public int Minimum => Concurrency / ActiveNodes;
    public int Maximum => (int)(((long)Concurrency + ActiveNodes - 1) / ActiveNodes);
    public ProxySlotPlan(int concurrency, int nodeCount)
    {
        if (concurrency < 1 || nodeCount < 1) throw new ArgumentOutOfRangeException();
        Concurrency = concurrency; NodeCount = nodeCount;
    }
    public int NodeIndex(int workerSlot)
    {
        if (workerSlot < 0 || workerSlot >= Concurrency) throw new ArgumentOutOfRangeException(nameof(workerSlot));
        return workerSlot % NodeCount;
    }
}
