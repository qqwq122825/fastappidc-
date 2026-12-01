namespace Node.Engine;

/// <summary>Completed-result average over a full >=1s interval; never a short commit batch.</summary>
public sealed class CompletionRateWindow
{
    public long SampleAtMs { get; private set; }
    public long WindowMs { get; private set; }
    public long SampleRows { get; private set; }
    public double Current { get; private set; }
    private long previousRows;
    public bool TrySample(long elapsedMs,long completed)
    {
        if(elapsedMs<SampleAtMs||completed<previousRows)throw new ArgumentOutOfRangeException();
        var elapsed=elapsedMs-SampleAtMs;if(elapsed<1000)return false;
        SampleRows=completed-previousRows;WindowMs=elapsed;Current=SampleRows*1000d/elapsed;
        previousRows=completed;SampleAtMs=elapsedMs;return true;
    }
}
