namespace Node.Engine.Verification;

public enum WebReviewOutcome { NotConfigured, RequiresUserAction, Reviewed, Failed }

/// <summary>Transient context only. Reuse the worker's device/proxy and lazy record.
/// Implementations must honor cancellation and use Account.Stages.RunAsync separately
/// for EACH independent HTTP request. Never log credentials, cookies or response bodies.</summary>
public readonly record struct WebReviewRequest(AccountVerificationRequest Account, AccountVerificationResult Primary)
{
    public override string ToString()=>"WebReviewRequest [redacted]";
}

// Review is an annotation, NOT evidence of password/MFA success.
public sealed record WebReviewResult(WebReviewOutcome Outcome, string Reason="", bool IsSimulated=false);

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
