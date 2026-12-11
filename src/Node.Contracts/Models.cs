namespace Node.Contracts;

public enum ProxyKind { Direct, Http, Socks5 }

public sealed record ProbeRequest
{
    public string RunId { get; init; } = Guid.NewGuid().ToString("N");
    public ProxyKind ProxyKind { get; init; }
    public string ProxyAddress { get; init; } = "";
    public string Username { get; init; } = "";
    public string Password { get; init; } = "";
    public int Concurrency { get; init; } = 1;
    public int Count { get; init; } = 1;
    public int TimeoutSeconds { get; init; } = 15;
    public int RetryCount { get; init; }
    public bool CheckExitIp { get; init; } = true;
    public List<ProxyPoolNode> ProxyNodes { get; init; } = [];
}

public sealed record ProbeResult
{
    public int Index { get; init; }
    public int HostPid { get; init; }
    public string Outcome { get; init; } = "";
    public int? StatusCode { get; init; }
    public long StartTicks { get; init; }
    public long EndTicks { get; init; }
    public long ElapsedMs { get; init; }
    public string Error { get; init; } = "";
    public ProxyKind ProxyKind { get; init; }
    public string ProxyAddress { get; init; } = "";
    public string ExitIp { get; init; } = "";
    public string ExitIpError { get; init; } = "";
    public int GoogleAttempts { get; init; }
    public int ExitAttempts { get; init; }
}

public sealed record RunSnapshot
{
    public List<ProxyPoolNode> ProxyNodes { get; init; } = [];
    public string RunId { get; init; } = "";
    public string State { get; init; } = "Idle";
    public int HostPid { get; init; }
    public int Concurrency { get; init; }
    public int RetryCount { get; init; }
    public int TimeoutSeconds { get; init; } = 15;
    public int Total { get; init; }
    public int Pending { get; init; }
    public int InFlight { get; init; }
    public int PeakInFlight { get; init; }
    public int Succeeded { get; init; }
    public int Failed { get; init; }
    public int Cancelled { get; init; }
    public long ElapsedMs { get; init; }
    public string ProxyLabel { get; init; } = "";
    public ProxyKind ProxyKind { get; init; }
    public string ProxyAddress { get; init; } = "";
    public string ExitIp { get; init; } = "";
    public string ExitIpError { get; init; } = "";
    public List<ProbeResult> Results { get; init; } = [];
    public List<string> Logs { get; init; } = [];
}

public sealed record CpuRequest
{
    public int Limit { get; init; } = 1_000_000;
    public int Degree { get; init; } = 1;
}

public sealed record CpuResult
{
    public int ProcessorCount { get; init; }
    public int Degree { get; init; }
    public int ObservedWorkers { get; init; }
    public long PrimeCount { get; init; }
    public long ElapsedMs { get; init; }
}

public sealed record HealthInfo
{
    private static readonly System.Reflection.Assembly BuildAssembly=typeof(HealthInfo).Assembly;
    public static string CurrentVersion {get;}=System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyFileVersionAttribute>(BuildAssembly)?.Version??"UNKNOWN";
    public static string CurrentCommit {get;}=ReadCommit();
    public static string CurrentBuildDate {get;}=System.Reflection.CustomAttributeExtensions.GetCustomAttributes<System.Reflection.AssemblyMetadataAttribute>(BuildAssembly).FirstOrDefault(value=>value.Key=="BuildDateUtc8")?.Value??"UNKNOWN";
    public static string CurrentBuild {get;}=$"v{CurrentVersion} · {CurrentBuildDate} · {CurrentCommit}";
    private static string ReadCommit()
    {
        var version=System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(BuildAssembly)?.InformationalVersion??"";
        var at=version.IndexOf('+');if(at<0||version.Length-at<8)return "UNKNOWN";
        var revision=version[(at+1)..];return revision[..7];
    }
    public string BuildId {get;init;}=CurrentBuild;
    public int ListenPort {get;init;}
    public int Pid { get; init; }
    public string Version { get; init; } = CurrentVersion;
    public string CommitId {get;init;}=CurrentCommit;
    public string BuildDate {get;init;}=CurrentBuildDate;
    public int ProcessorCount { get; init; } = Environment.ProcessorCount;
}

public sealed record ActivitySnapshot
{
    public int HostPid { get; init; }
    public bool NetworkBusy { get; init; }
    public bool CpuBusy { get; init; }
    public bool FileBusy { get; init; }
    public string NetworkState { get; init; } = "Idle";
    public string NetworkClient { get; init; } = "";
    public string CpuClient { get; init; } = "";
}

public sealed record ProxyPoolNode
{
    public string Address { get; init; } = "";
    public ProxyKind ProxyKind { get; init; } = ProxyKind.Socks5;
}

public sealed record ProxyPoolSnapshot
{
    public List<ProxyPoolNode> Nodes { get; init; } = [];
    public string State { get; init; } = "Idle";
    public int WorkConcurrency { get; init; }
    public int BatchRequests { get; init; }
}

public sealed record ProxyPoolImportRequest
{
    public string SourceUrl { get; init; } = "";
    public string Text { get; init; } = "";
    public ProxyKind ProxyKind { get; init; } = ProxyKind.Socks5;
    public bool ReplaceExisting { get; init; }
    public int WorkConcurrency { get; init; }
}

public sealed record ProxyPoolImportResult
{
    public string Outcome { get; init; } = "";
    public int Added { get; init; }
    public int Duplicates { get; init; }
    public int InvalidLines { get; init; }
    public int Skipped { get; init; }
    public bool LimitReached { get; init; }
    public int Total { get; init; }
    public string RequiredIp { get; init; } = "";
    public string Message { get; init; } = "";
    public List<ProxyPoolNode> Nodes { get; init; } = [];
    public List<ProxyPoolNode> LatestNodes { get; init; } = [];
}

public sealed record ProxyApiSettings
{
    /// <summary>轮换网关：`host:port:账号:密码`。填了就只用它，代理 API 的 IP 列表不再使用。</summary>
    public string GatewayEndpoint {get;init;}="";

    public int ListenPort {get;init;}=8776;
    public long StartRow {get;init;}
    public bool PublicHeadersThroughProxy {get;init;}
    public int PublicHeaderReuse {get;init;}=15;
    // Hidden compatibility setting; the main UI always uses0 (TTL/quality rotation only).
    public int ProxyMaxUses {get;init;}
    public int DeviceMaxUses {get;init;}=100;
    public int DeviceCooldownSeconds {get;init;}
    public bool SkipAfterAccountSuccess {get;init;}
    public bool LowIpMode {get;init;}=true;
    // Low-IP entry-pool target. 0 keeps the built-in 200.
    public int LowIpPoolTarget {get;init;}=200;
    public bool DebugMode {get;init;}
    public string SourceUrl { get; init; } = "";
    public ProxyKind ProxyKind { get; init; } = ProxyKind.Socks5;
    public int Concurrency { get; init; } = 20;
    public int RetryCount { get; init; }
    public int TimeoutSeconds { get; init; } = 15;
}

public sealed record ProxyApiTestResponse
{
    public string Outcome { get; init; } = "";
    public string RequiredIp { get; init; } = "";
    public string Message { get; init; } = "";
    public RunSnapshot? Snapshot { get; init; }
}
