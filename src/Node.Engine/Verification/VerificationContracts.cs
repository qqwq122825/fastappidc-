using Node.Engine.Apple;
using System.Text;

namespace Node.Engine.Verification;

public sealed record DeviceRegistrationRequest(string Owner, string TaskId, int WorkerSlot,RequestStageRunner? Stages=null,
    string ProxyAddress="", bool PublicHeadersThroughProxy=false, int PublicHeaderReuse=15,Func<CancellationToken,Task<string>>? FreshProxy=null,
    bool ForceNewIdentity=false,object? FreshPreparationScope=null,
    // Optional worker-owned transports. Registration then reuses the clients the worker
    // already holds instead of building one per HTTP call.
    IAccountVerifierTransport? Transport=null,
    // 网关模式：注册链路也要走代理（此时凭据由 RouteFactory 提供，地址里不带账号）。
    bool ProvisionThroughProxy=false, Func<string,object?>? RouteFactory=null);
/// <summary>Two long-lived clients per worker. They differ only in TLS policy: <see cref="Apple"/>
/// may add the configured extra root for Apple hosts, <see cref="Anisette"/> must not.</summary>
public interface IAccountVerifierTransport
{
    HttpClient Anisette(string proxyAddress);
    HttpClient Apple(string proxyAddress);
}
public interface IProxyBoundDevice
{
    string ProxyAddress { get; }
    bool PublicHeadersThroughProxy { get; }
    int ReuseLimit { get; }
}
// State is owned by the implementation, never serialized into task/log records.
public interface IDeviceLifetime
{
    int Used { get; }
    ValueTask<int> ConsumeAsync(int limit,CancellationToken token);
    ValueTask MarkRetiredAsync(CancellationToken token);
    ValueTask CheckpointAsync(CancellationToken token);
}
public sealed record RegisteredDevice(string Id, DateTimeOffset CreatedUtc, object? State = null, string Model = "", string OsVersion = "")
{
    public IDeviceLifetime? Lifetime {get;init;}
}
public sealed record DeviceInventorySnapshot(int Provisioned,int Incomplete,int Registering,int PreparingHeaders)
{
    public int WaitingRegistration {get;init;}
    public int WaitingHeaders {get;init;}
    public int InitialHeaders {get;init;}
    public int PendingDeletion {get;init;}
}
public interface IDeviceInventorySource
{
    DeviceInventorySnapshot Inventory();
}
public interface IDeviceRegistrar
{
    Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request, CancellationToken token);
    Task RetireAsync(RegisteredDevice device, CancellationToken token);
    Task RebindProxyAsync(RegisteredDevice device,string proxyAddress,CancellationToken token)=>Task.CompletedTask;
    Task RebindProxyAsync(RegisteredDevice device,string proxyAddress,RequestStageRunner stages,CancellationToken token,IAccountVerifierTransport? transport=null)
        =>stages.RunAsync("公共头/重新绑定",ct=>RebindProxyAsync(device,proxyAddress,ct),token);
    // Healthy route rotation only changes where the next account/header refresh goes.
    // Implementations may preserve an unexpired public-header generation here.
    Task MoveProxyAsync(RegisteredDevice device,string proxyAddress,CancellationToken token)
        =>Task.CompletedTask; // Route-aware implementations override this; never force Rebind as a fallback.
    Task MoveProxyAsync(RegisteredDevice device,string proxyAddress,RequestStageRunner stages,CancellationToken token)
        =>stages.RunAsync("公共头/缓存换入口",ct=>MoveProxyAsync(device,proxyAddress,ct),token);
    Task DeleteAsync(RegisteredDevice device,CancellationToken token)=>RetireAsync(device,token);
    Task DiscardRegistrationAsync(DeviceRegistrationRequest request,CancellationToken token)=>Task.CompletedTask;
}
public enum AccountOutcome { PasswordCorrect, PasswordIncorrect, NotActivated, Locked, TwoFactor, NotExists, Timeout, Other }
public sealed record AccountCredentials(string Account, string Password){public override string ToString()=>"AccountCredentials [redacted]";}
// Lazy bounded input access: the mock does not open/read credentials. A replacement
// verifier may explicitly call ReadCredentialsAsync; never log the returned value.
public readonly record struct AccountRecord(string SourcePath, long LineNumber, long Offset, long Length)
{
    public async ValueTask<AccountCredentials> ReadCredentialsAsync(CancellationToken token)
    {
        if(Length is <=0 or >DataFileWorkspace.MaximumLineBytes)throw new FormatException("Account line size invalid.");
        var bytes=new byte[(int)Length];await using var stream=new FileStream(SourcePath,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);stream.Position=Offset;await stream.ReadExactlyAsync(bytes,token);
        var skip=LineNumber==1&&bytes.AsSpan().StartsWith(new byte[]{239,187,191})?3:0;
        if(!AccountPasswordFormat.TrySplit(bytes.AsSpan(skip),out var separator,out var delimiter))throw new FormatException("Account delimiter invalid.");
        var utf8=new UTF8Encoding(false,true);return new(utf8.GetString(bytes,skip,separator),utf8.GetString(bytes,skip+separator+delimiter,bytes.Length-skip-separator-delimiter));
    }
}
public sealed class AccountPreparationStoppedException():OperationCanceledException("用户停止；尚未取得账号业务结论，可重跑此行。");
public sealed class ProxyLeaseExpiredException():IOException("入口租约已硬过期；尚未发送本次业务请求。");
public readonly record struct AccountVerificationRequest(AccountRecord Record, RegisteredDevice? Device, string ProxyAddress, int DelayMs, int Seed, int SuccessPercent,RequestStageRunner? Stages=null)
{
    public CancellationToken PreparationStop {get;init;}
    public bool PreparedAdmission {get;init;}
    public Func<bool>? RouteIsValid {get;init;}
}
public sealed record VerificationEvidence(int? HttpStatus=null,string BusinessCode="",string WebReview="未执行",string Reason="",string TimeoutDetail="",bool IsSimulated=false)
{
    public int? Stage {get;init;}
    public long? Ec {get;init;}
    public string? Hsc {get;init;}
    public string? Au {get;init;}
    public bool IsTimeout {get;init;}
    public Node.Contracts.SoftwareError? SoftwareError {get;init;}
    public string SpdDiagnostic {get;init;}="";
}
public enum RecoveryAction { None, ReplaceIp, ReplaceDevice, ReplaceIpAndDevice }
// Au is a structured primary-response signal, not a substring parsed from Reason.
public readonly record struct AccountVerificationResult(AccountOutcome Outcome, bool RetireDevice = false, VerificationEvidence? Evidence=null, string? Au=null, bool Retryable=false,RecoveryAction Recovery=RecoveryAction.None,int SrpComputeMicroseconds=0);
public interface IAccountVerifier
{
    Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request, CancellationToken token);
}
// Optional, device-bound readiness before account admission. Preparing must not
// consume a device/header use; readiness queries are RAM-only and nonblocking.
public interface IAccountVerifierPreparation
{
    Task PrepareForAccountAsync(RegisteredDevice? device,RequestStageRunner stages,CancellationToken token);
    bool IsReadyForAccount(RegisteredDevice? device);
}
public interface IAccountVerifierSession : IAsyncDisposable
{
    Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request, CancellationToken token);
}
public interface IAccountVerifierSessionFactory
{
    IAccountVerifierSession CreateSession();
    /// <summary>按 worker 槽位建会话：网关模式下会话名（=出口 IP）随槽位固定。</summary>
    IAccountVerifierSession CreateSession(int workerSlot) => CreateSession();
}

/// <summary>网关模式：失败需要换出口时，由会话换代次（新连接 + 新会话 → 新 IP）。</summary>
public interface IRouteRotator
{
    void RotateRoute();
}

/// <summary>网关模式：把池里的地址换成"带凭据与会话"的路由，供注册链路使用。</summary>
public interface IGatewayRouteProvider
{
    AppleProxyRoute RouteFor(string address);
}
