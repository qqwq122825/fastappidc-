namespace Node.Contracts;

// Explicit allow-list: never include task names, paths, account rows, endpoints,
// device identities, exception messages or request/response bodies in this report.
public sealed record WorkerStageSample(int WorkerSlot,string Stage,long Row,int Attempt,double ElapsedMs,double BudgetMs);
public sealed record ActiveRequestSample(string Stage,int Count,double OldestMs);
public sealed record RequestActivityTotals(long Started=0,long Ended=0,long Failed=0,long TimedOut=0,long Cancelled=0);
public sealed record HeadRequestSample(string Stage,int Attempt,double ElapsedMs,double BudgetMs);
public sealed record DiagnosticProbeTiming(string RequestId,int ServerPid,DateTimeOffset ServerReceivedUtc,
    DateTimeOffset? ServerHandlerStartedUtc=null,DateTimeOffset? ServerReadyUtc=null,DateTimeOffset? ServerResponseStartingUtc=null,DateTimeOffset? ServerResponseCompletedUtc=null,
    double? ServerBeforeHandlerMs=null,double? ServerHandlingMs=null,double? ServerReceiveToResponseStartMs=null,double? ServerReceiveToCompletedMs=null,int? ResponseStatus=null,string ReceivePoint="");
public sealed record StallWorkSnapshot
{
    public List<WorkerStageSample> WorkerRequests {get;init;}=[];
    public long RowsClaimed {get;init;}
    public double StageBudgetMs {get;init;}
    public WorkspaceLockSample? WorkspaceLock {get;init;}
    public OrderedCommitSample? OrderedCommit {get;init;}
    public long HeadRequestsRow {get;init;}
    public List<HeadRequestSample> HeadRequests {get;init;}=[];
    public int? OutputChannelCount {get;init;}
    public string Availability {get;init;}="NoTask";
    public string State {get;init;}="";
    public bool Paused {get;init;}
    public bool Stopping {get;init;}
    public long RowsRead {get;init;}
    public long RowsFinished {get;init;}
    public long RowsCommitted {get;init;}
    public long ResultsAwaitingCommit {get;init;}
    public int InFlight {get;init;}
    public int Concurrency {get;init;}
    public int DeviceIdle {get;init;}
    public int DeviceLeased {get;init;}
    public int DeviceRegistering {get;init;}
    public long DevicePreparationFailures {get;init;}
    public bool UsesDevices {get;init;}
    public bool UsesProxy {get;init;}
    public int ProxyAvailable {get;init;}
    public int ProxyUsable {get;init;}
    public int ProxyCooling {get;init;}
    public int DeferredPending {get;init;}
    public List<ActiveRequestSample> ActiveRequests {get;init;}=[];
    public RequestActivityTotals Requests {get;init;}=new();
}
public sealed record StallBackendSnapshot
{
    public DiagnosticProbeTiming? ProbeTiming {get;init;}
    public DateTimeOffset Utc {get;init;}=DateTimeOffset.UtcNow;
    public string BuildVersion {get;init;}="";
    public double ProcessProbeMs {get;init;}
    public double WorkProbeMs {get;init;}
    public double HandlerMs {get;init;}
    public StatusPollSample? StatusPoll {get;init;}
    public int Pid {get;init;}
    public int ProcessorCount {get;init;}=Environment.ProcessorCount;
    public long WorkingSetBytes {get;init;}
    public double CpuTotalMs {get;init;}
    public int ProcessThreads {get;init;}
    public int ThreadPoolThreads {get;init;}
    public long ThreadPoolPending {get;init;}
    public long ManagedBytes {get;init;}
    public int Gen2Collections {get;init;}
    public int FileGateWaiting {get;init;}
    public bool FileGateActive {get;init;}
    public double FileGateHeldMs {get;init;}
    public StallWorkSnapshot Work {get;init;}=new();
}

public sealed record StallPhaseSample(string Phase,long Completed,double LastMs,double MaxMs)
{
    public double TotalMs {get;init;}
}
public sealed record WorkspaceLockSample
{
 public string Coverage {get;init;}="";public string CurrentSite {get;init;}="";public string LastSite {get;init;}="";public string MaxHoldSite {get;init;}="";public string MaxWaitSite {get;init;}="";
 public double CurrentHoldMs {get;init;}public int Waiting {get;init;}public long Acquisitions {get;init;}
 public double LastWaitMs {get;init;}public double LastHoldMs {get;init;}public double MaxWaitMs {get;init;}public double MaxHoldMs {get;init;}
}
public sealed record CheckpointPersistenceSample
{
 public bool MetadataActive {get;init;}public bool HistoryActive {get;init;}
 public string Phase {get;init;}="";public double PhaseAgeMs {get;init;}
 public long MetadataWrites {get;init;}public double LastMetadataMs {get;init;}public double MaxMetadataMs {get;init;}
 public long HistoryWrites {get;init;}public double LastHistoryMs {get;init;}public double MaxHistoryMs {get;init;}
}
public sealed record OrderedCommitSample
{
 public CheckpointPersistenceSample? CheckpointPersistence {get;init;}
 public string PhaseOwner {get;init;}="";public string ConsumerPhase {get;init;}="";

 public string Phase {get;init;}="";public double PhaseAgeMs {get;init;}public long NextPhysicalRow {get;init;}
 public bool HeadClaimed {get;init;}public double HeadClaimAgeMs {get;init;}public bool HeadReturned {get;init;}
 public double? HeadInactiveMs {get;init;}public bool HeadResultQueued {get;init;}public string RowDeadlineKind {get;init;}="";
 public int WaitingResults {get;init;}public long ActualRowsWritten {get;init;}public long PublishedRowsCommitted {get;init;}
 public double? PublishedAgeMs {get;init;}public int RowDeadlineSeconds {get;init;}public List<StallPhaseSample> Timings {get;init;}=[];
}
public sealed record StatusPollSample
{
 public long Completed {get;init;}public int Active {get;init;}public double OldestActiveMs {get;init;}public double LastServerMs {get;init;}
 public double? LastCompletedAgeMs {get;init;}public double? PreviousWebRoundTripMs {get;init;}public double? PreviousWebRenderAgeMs {get;init;}
 public double? WebObservationAgeMs {get;init;}
}

public sealed record StallSidebandFrame
{
 public List<DiagnosticProbeTiming> ProbeTimings {get;init;}=[];
 public DateTimeOffset Utc {get;init;}public int Pid {get;init;}public string BuildVersion {get;init;}="";
 public string TaskCorrelationId {get;init;}="";public StallWorkSnapshot Work {get;init;}=new();
 public double? ProcessCpuPercent {get;init;}public double? MachineCpuPercent {get;init;}public double? EffectiveCpuCores {get;init;}
 public int ProcessorCount {get;init;}=Environment.ProcessorCount;public double ObservationIntervalMs {get;init;}public double SamplerDelayMs {get;init;}
 public long WorkingSetBytes {get;init;}public long ManagedBytes {get;init;}public int Gen2Collections {get;init;}
 public double GcTotalPauseMs {get;init;}public double? GcPauseDeltaMs {get;init;}public long LastGcIndex {get;init;}public double LastGcPauseMs {get;init;}
 public int ThreadPoolThreads {get;init;}public long ThreadPoolPending {get;init;}
}
public sealed record StallSidebandReading
{
 public double AgeMs {get;init;}public bool Fresh {get;init;}public StallSidebandFrame Frame {get;init;}=new();
}
