namespace Node.Engine.Verification;

public enum WebReviewOutcome { NotConfigured, RequiresUserAction, Reviewed, Failed }

/// <summary>Independent Web-page HTTP protocol context, NOT a device protocol.
/// No device, baseid, device state or device connection is exposed. The implementation
/// owns its per-call CookieContainer/session; never derive it from device registration.
/// Honor cancellation and use Stages.RunAsync separately for EACH HTTP request.
/// Never log credentials, cookies or response bodies.</summary>
public readonly record struct WebReviewRequest(AccountRecord Record, string ProxyAddress,
    RequestStageRunner? Stages, AccountVerificationResult Primary)
{
    public override string ToString()=>"WebReviewRequest [redacted]";
}

// Review is an annotation, NOT evidence of password/MFA success. Verdict carries an
// explicit Apple conclusion (e.g. IDMSA proved the password) and is the only way a
// review may replace the primary classification.
public sealed record WebReviewResult(WebReviewOutcome Outcome, string Reason="", bool IsSimulated=false, AccountOutcome? Verdict=null);

public interface IWebReviewVerifier
{
    Task<WebReviewResult> ReviewAsync(WebReviewRequest request, CancellationToken token);
}

/// <summary>Shipping default: deliberately NO HTTP, no credential read, no fake success.</summary>
public sealed class NotConfiguredWebReviewVerifier : IWebReviewVerifier
{
    private static readonly Task<WebReviewResult> Pending=Task.FromResult(new WebReviewResult(
        WebReviewOutcome.NotConfigured,"Web复核接口未接入，仍需二次验证。"));
    public Task<WebReviewResult> ReviewAsync(WebReviewRequest request,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();return Pending;
    }
}
