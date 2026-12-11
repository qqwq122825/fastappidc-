namespace Node.Contracts;

public sealed record ClearDataRequest { public bool Confirm { get; init; } }

public sealed record LocalDataFileRequest { public string Path { get; init; } = ""; public bool PrepareOnly { get; init; } }
public sealed record LocalFileOpenView
{
    public string Ticket { get; init; } = "";
    public string State { get; init; } = "Detecting";
    public string Name { get; init; } = "";
    public long BytesProcessed { get; init; }
    public long TotalBytes { get; init; }
    public string Encoding { get; init; } = "";
    public bool Converting { get; init; }
    public string Message { get; init; } = "";
    public DataFileView? Result { get; init; }
}
public sealed record UploadFileRequest
{
    public string Name { get; init; } = "";
    public long Size { get; init; }
    public string Fingerprint { get; init; } = "";
}
public sealed record UploadFileView
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public long Size { get; init; }
    public long Received { get; init; }
    public int ChunkSize { get; init; } = 4 * 1024 * 1024;
    public string Fingerprint { get; init; } = "";
    public string State { get; init; } = "Uploading";
    public string SourceEncoding { get; init; } = "";
    public bool EncodingConverted { get; init; }
    public long NormalizedSize { get; init; }
}
public sealed record DataFileView
{
    // One-based physical source line selected when this run was started.
    public long StartRow { get; init; }
    public bool PublicHeadersThroughProxy { get; init; }
    public int PublicHeaderReuse { get; init; } = 15;
    public int WebReviewContractVersion { get; init; }
    public int ResumeVersion { get; init; }
    public int ResumeCount { get; init; }
    public long ResumeStartByte { get; init; }
    public long ResumeStartRow { get; init; }
    public long AccountSuccessRebuildFromRow { get; init; }
    public string ChecksumScope { get; init; }="";
    public bool SkipAfterAccountSuccess { get; init; }
    public long AccountsSucceeded { get; init; }
    // Only rows skipped because this exact account already produced PasswordCorrect.
    // Empty/malformed rows are deliberately excluded from this operator metric.
    public long AccountsSkipped { get; init; }
    public double AccountSuccessWriteMs { get; init; }
    public long AccountSuccessWritten { get; init; }
    public int AccountSuccessPendingPeak { get; init; }
    public bool UseDevicePool { get; init; }
    public int DeviceIndexVersion { get; init; }
    public int SqliteResultsVersion { get; init; }
    public int VerificationEvidenceVersion { get; init; }
    public int VerificationDurationVersion { get; init; }
    public int SrpComputeDurationVersion { get; init; }
    public string SrpBackend { get; init; } = "";
    public int DeviceMaxUses { get; init; }
    public int DeviceCooldownMs { get; init; }
    public int RequestStageTimeoutSeconds { get; init; }
    public int DeviceIdle { get; init; }
    public int DeviceLeased { get; init; }
    public int DeviceRegistering { get; init; }
    // Identities present on disk and reusable; the pool itself starts empty and rents lazily.
    public int DeviceIdentities { get; init; }
    public long DevicePreparationFailures { get; init; }
    public long DevicesRegistered { get; init; }
    public long DevicesReused { get; init; }
    public long DevicesRetired { get; init; }
    public long DeviceUsesStarted { get; init; }
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Source { get; init; } = "";
    public string State { get; init; } = "Preparing";
    public bool Paused { get; init; }
    // A cooperative stop has closed admission, but rows already claimed by workers
    // are still allowed to finish and be persisted.
    public bool Stopping { get; init; }
    public int StopGraceSeconds { get; init; }
    public string Error { get; init; } = "";
    public string Mode { get; init; } = "ParseOnly_NoBusinessValidation";
    public string CreatedUtc { get; init; } = "";
    // Relative to the data directory; result indexes/logs are grouped by UTC+8 time.
    public string ResultDirectory { get; init; } = "";
    // Mode is the durable fact that validation was started. Effective concurrency can
    // legitimately become zero when stop closes admission before the first row is claimed.
    // RowsClaimed counts slots actually taken by a worker; RowsRead counts read-ahead.
    public long RowsClaimed {get;init;}
    public bool ValidationStarted => Mode is "LocalMock_AccountPassword_NoNetwork" or "ProxyGreetingMock_NoConnectTarget_NoGoogle";
    public long TotalBytes { get; init; }
    public long BytesRead { get; init; }
    public long TotalRows { get; init; }
    public long RowsCommitted { get; init; }
    // Changes when an already committed result is updated. A recent-row FIFO
    // uses RowsCommitted for appended suffixes and this version for in-place edits.
    public long PreviewContentVersion { get; init; }
    // Returned attempts can lead the durable source-ordered prefix while a task runs.
    public long RowsFinished { get; init; }
    public long ResultsAwaitingCommit { get; init; }
    // Rows committed with an explicit "no business conclusion" placeholder because the row never
    // returned a result (worker gone or past its per-row deadline). Never a password verdict.
    public long RowsRecovered { get; init; }
    public long LatestIssueRow { get; init; }
    public string LatestIssue { get; init; } = "";
    // Complete lines admitted to the bounded task window, not header samples or results.
    // Null allows old persisted manifests/fixtures to fall back to their known total.
    public long? RowsRead { get; init; }
    public long PreflightBytes { get; init; }
    public int PreflightRows { get; init; }
    public string HeaderEncoding { get; init; } = "";
    public string DetectedRecordFormat { get; init; } = "";
    public Dictionary<string, long> Counts { get; init; } = new();
    public string Sha256 { get; init; } = "";
    public long ElapsedMs { get; init; }
    public double ReadMs { get; init; }
    public double ScanMs { get; init; }
    public double CommitMs { get; init; }
    public double MiBPerSecond { get; init; }
    public double RowsPerSecond { get; init; }
    public double CurrentRowsPerSecond { get; init; }
    public int SpeedAverageSeconds { get; init; }
    public long CurrentSpeedSampleMs { get; init; }
    public long CurrentSpeedWindowMs { get; init; }
    public long CurrentSpeedSampleRows { get; init; }
    public long PeakManagedBytes { get; init; }
    public long WorkingSetBytes { get; init; }
    public int BufferBudgetBytes { get; init; } = 6 * 1024 * 1024;
    public long ResultIndexBytes { get; init; }
    public int Concurrency { get; init; }
    public int MockDelayMs { get; init; }
    public int MockMinDelayMs { get; init; }
    public int MockMaxDelayMs { get; init; }
    public int ScheduledDelayMinMs { get; init; }
    public int ScheduledDelayMaxMs { get; init; }
    public double MeanObservedWaitMs { get; init; }
    public int MockSuccessPercent { get; init; }
    public int MockSeed { get; init; }
    public bool RowFormatValidation { get; init; }
    public bool ProxyFlow { get; init; }
    public int ProxyNodeCount { get; init; }
    public int ProxyActiveNodeCount { get; init; }
    public int ProxySlotsPerNodeMin { get; init; }
    public int ProxySlotsPerNodeMax { get; init; }
    public int ProxyAssignmentVersion { get; init; }
    public bool DebugMode { get; init; }
    public int ProxyTtlSeconds { get; init; } = 60;
    // 0 means low-IP mode: keep sharing the entry until TTL/quality replacement.
    public int ProxyMaxUses { get; init; }
    public bool LowIpMode { get; init; } = true;
    public int ProxyPoolTarget { get; init; }
    public int ProxyPoolRefillFloor { get; init; }
    public int ProxyPoolAvailable { get; init; }
    public int ProxyPoolUsable { get; init; }
    public int ProxyPoolExpired { get; init; }
    public int ProxyPoolEvicted { get; init; }
    public int ProxyPoolCooling { get; init; }
    public int ProxyPoolRefills { get; init; }
    public int ProxyPoolDraining { get; init; }
    public int ProxyPoolRetained { get; init; }
    public int ProxyPoolRotations { get; init; }
    public long ProxyEntryFailures { get; init; }
    public long BusinessTimeouts { get; init; }
    public long DeferredTimeoutsQueued { get; init; }
    public long DeferredRetriesCompleted { get; init; }
    public long DeferredRetriesResolved { get; init; }
    public string DeferredRetryPhase { get; init; } = "";
    public string ProxyPoolState { get; init; } = "";
    public string ProxyPoolError { get; init; } = "";
    public long DebugAttemptsWritten { get; init; }
    public long ProxyHandshakeAttempts { get; init; }
    public long ProxyHandshakeSucceeded { get; init; }
    public int InFlight { get; init; }
    public int PeakInFlight { get; init; }
    public Dictionary<string,int> ActiveStages { get; init; } = new();
    public int QueueCapacity { get; init; }
    public int ReorderPeak { get; init; }
    public int ProcessorCount { get; init; }
    public double CpuTotalMs { get; init; }
    public double CpuCurrentPercent { get; init; }
    public double CpuAveragePercent { get; init; }
    public double CpuPeakPercent { get; init; }
    public double EffectiveCpuCores { get; init; }
    public int ProcessThreads { get; init; }
    public long PeakWorkingSetBytes { get; init; }
    public long LastExportBytes { get; init; }
    public long LastExportRows { get; init; }
    public double LastExportMs { get; init; }
    public double LastExportMiBPerSecond { get; init; }
    public string LastExportCategory { get; init; } = "";
}
public sealed record DataFileRow
{
    public string Account { get; init; } = "";
    public string Password { get; init; } = "";
    public int? HttpStatus { get; init; }
    public bool HttpIsSimulated { get; init; }
    public string BusinessCode { get; init; } = "";
    public string WebReview { get; init; } = "未执行";
    public string Reason { get; init; } = "";
    // Sanitized Apple server text retained for Other outcomes even when debug mode is off.
    // Authentication request bodies are never copied into this operator-facing field.
    public string AppleRawReason { get; init; } = "";
    public string TimeoutDetail { get; init; } = "";
    // Primary account verification only; excludes proxy acquisition, device registration,
    // public-header refresh, cooldown and Web review.
    public int VerificationElapsedMs { get; init; }
    public int SrpComputeMicroseconds { get; init; }
    public int? Stage {get;init;}
    public long? Ec {get;init;}
    public string? Hsc {get;init;}
    public string? Au {get;init;}
    [System.Text.Json.Serialization.JsonIgnore] public int ProxyCatalogId {get;init;}
    [System.Text.Json.Serialization.JsonIgnore] public int DeviceCatalogId {get;init;}
    public SoftwareError? SoftwareError {get;init;}
    public int TimeoutCount { get; init; }
    public string DeviceId { get; init; } = "";
    public string DeviceModel { get; init; } = "";
    public string DeviceOsVersion { get; init; } = "";
    public int DeviceUsed { get; init; }
    public int DeviceMaxUses { get; init; }
    public long LineNumber { get; init; }
    public string Status { get; init; } = "";
    public long ByteOffset { get; init; }
    public long ByteLength { get; init; }
    public string Detail { get; init; } = "";
    public string ProxyAddress { get; init; } = "";
    public string Preview { get; init; } = "";
    public bool Truncated { get; init; }
}
public sealed record DataFilePage
{
    public bool Preview {get;init;}
    public bool HasMore {get;init;}
    public string Query {get;init;}="";
    public long Total { get; init; }
    public long Page { get; init; }
    public int PageSize { get; init; }
    public double QueryMs { get; init; }
    public bool LiveCache { get; init; }
    public int LiveCapacity { get; init; }
    public long ReturnedTotal { get; init; }
    public List<DataFileRow> Rows { get; init; } = [];
}

// Synthetic outcomes only. Optional proxy flow negotiates SOCKS5, never an account target.
public sealed record FileSimulationRequest
{
    // Bounded read-ahead: live pre-read rows are capped instead of following free memory.
    public const int DefaultMaxBufferedRows = 524288;
    // Low-IP mode keeps a shared entry pool; this is its target size (multi-IP mode uses concurrency).
    public const int DefaultLowIpPoolTarget = 200;
    public bool KeepPreparingDevices {get;init;}=true;
    // 0 preserves the legacy adaptive policy. Positive values bound live read-ahead.
    public int MaxBufferedRows {get;init;}
    // 0 keeps DefaultLowIpPoolTarget. Only used when LowIpMode is on.
    public int LowIpPoolTarget {get;init;}
    // 0 means the first physical line; a positive value is one-based and inclusive.
    public long StartRow { get; init; }
    public bool PublicHeadersThroughProxy { get; init; }
    // 网关模式：只有一条固定入口（凭据在设置里），换出口靠换代次；跳过探测与池补/淘汰。
    public bool GatewayMode { get; init; }
    public int PublicHeaderReuse { get; init; } = 15;
    // Enabled by both UIs; false keeps low-level legacy throughput fixtures compatible.
    public bool SkipAfterAccountSuccess { get; init; }
    // Main UIs always enable this. False preserves low-level legacy I/O fixtures.
    public bool UseDevicePool { get; init; }
    public int DeviceMaxUses { get; init; } = 100;
    public int DeviceCooldownSeconds { get; init; } = 0;
    public bool DebugMode { get; init; }
    // Main UI always60s; short values are available only for finite offline fixtures.
    public int ProxyTtlSeconds { get; init; } = 60;
    // Compatibility/testing override. 0 is the main low-IP mode and disables count rotation.
    public int ProxyMaxUses { get; init; }
    // true: 200 shared entries. false: target equals concurrency.
    // In both modes business503 retains the entry; transport failures retire immediately,
    // while device/header preparation uses the pool's shared failure score.
    public bool LowIpMode { get; init; } = true;
    public long InitialProxyAgeMs { get; init; }
    // Legacy API/fixtures may opt into row format validation. The main UI uses false.
    public bool ValidateRowFormat { get; init; } = true;
    public bool UseProxyFlow { get; init; }
    // Legacy field name: each TCP/handshake/request gets a fresh budget, never the whole task.
    public int ProxyTimeoutSeconds { get; init; } = 15;
    // 0 derives the per-row budget from the stage timeout, retries and device cooldown.
    // A positive value is clamped to 1..3600s; finite offline fixtures use small values.
    public int RowDeadlineSeconds { get; init; }
    public int ProxyRetryCount { get; init; }
    // Main UI default: exhausted first-stage timeouts are replayed at the end with
    // fresh IP/device/header data until this per-row timeout counter is reached.
    public int DeferredTimeoutLimit { get; init; } = 20;
    public int Concurrency { get; init; } = 2000;
    // Positive DelayMs is a fixed-delay compatibility option for finite offline fixtures.
    public int DelayMs { get; init; }
    public int MinDelayMs { get; init; } = 3000;
    public int MaxDelayMs { get; init; } = 5000;
    public int SuccessPercent { get; init; } = 20;
    public int Seed { get; init; } = 20261201;
}

public sealed record TaskHistoryItem
{
    public string Id { get; init; }="";
    public string Name { get; init; }="";
    public string SourcePath { get; init; }="";
    public string State { get; init; }="";
    public string CreatedUtc { get; init; }="";
    public string UpdatedUtc { get; init; }="";
    public bool SourceAvailable { get; init; }
    public bool DebugMode { get; init; }
    public long RowsCommitted { get; init; }
    // Changes when an already committed result is updated. A recent-row FIFO
    // uses RowsCommitted for appended suffixes and this version for in-place edits.
    public long PreviewContentVersion { get; init; }
    public long TotalBytes { get; init; }
    public DataFileView View { get; init; }=new();
}
public sealed record TaskHistoryPage
{
    public long Total { get; init; }
    public int Offset { get; init; }
    public int Limit { get; init; }
    public List<TaskHistoryItem> Items { get; init; }=[];
}

public sealed record FileExportView
{
    // RowsWritten counts processed rows; rejected credentials are retained in the ZIP report.
    public long RejectedRows { get; init; }
    public string Format { get; init; } = "original";
    public string Id { get; init; } = "";
    public string FileId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Category { get; init; } = "all";
    public string State { get; init; } = "Preparing";
    public string Error { get; init; } = "";
    public long TotalRows { get; init; }
    public long RowsWritten { get; init; }
    public long ExpectedBytes { get; init; }
    public long BytesWritten { get; init; }
    public double Percent { get; init; }
    public double ElapsedMs { get; init; }
    public double MiBPerSecond { get; init; }
    public string Sha256 { get; init; } = "";
}

public sealed record ProxyAttemptTrace(long LineNumber,int Attempt,DateTimeOffset Utc,string Stage,string ProxyAddress,string Outcome,bool WillRetry,double DurationMs)
{
    public string DeviceId {get;init;}="";
    public string DeviceModel {get;init;}="";
    public string DeviceOsVersion {get;init;}="";
    public string FailureKind {get;init;}="";
    public double TimeoutSeconds {get;init;}
}

public sealed record DebugTracePage(long Total,int Offset,int Limit,List<ProxyAttemptTrace> Items);
