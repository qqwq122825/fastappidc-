namespace Node.Engine.Verification;

/// <summary>Only au=reper is routed here. Keeps primary HTTP/business evidence;
/// never turns a review-completed label into password-correct/MFA-complete.</summary>
public sealed class WebReviewCoordinator(IWebReviewVerifier reviewer)
{
    public const string TriggerAu="reper";
    public static bool Required(AccountVerificationResult primary)
        =>string.Equals(primary.Au,TriggerAu,StringComparison.Ordinal);

    public async Task<AccountVerificationResult> ReviewAsync(AccountVerificationRequest request,AccountVerificationResult primary,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();if(!Required(primary))return primary;
        var evidence=primary.Evidence??new VerificationEvidence();
        var label="复核失败";var detail="Web复核失败，仍需二次验证。";var timeout=evidence.TimeoutDetail;var simulated=evidence.IsSimulated;
        try
        {
            var reviewed=await reviewer.ReviewAsync(new(request,primary),token);
            token.ThrowIfCancellationRequested();
            if(reviewed.Reason.Length>512||!Enum.IsDefined(reviewed.Outcome))throw new InvalidDataException("Web review result exceeds contract.");
            label=reviewed.Outcome switch {WebReviewOutcome.NotConfigured=>"接口未接入",WebReviewOutcome.RequiresUserAction=>"需人工二次验证",WebReviewOutcome.Reviewed=>"已复核",_=>"复核失败"};
            detail=reviewed.Reason;simulated|=reviewed.IsSimulated;
        }
        catch(RequestStageTimeoutException error) when(!token.IsCancellationRequested)
        {label="复核超时";detail="Web复核请求阶段超时，仍需二次验证。";timeout=error.Message;}
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(Exception error) when(error is not OutOfMemoryException)
        {token.ThrowIfCancellationRequested();} // Safe fixed reason; never persist raw exception/HTTP bodies.
        var reason=evidence.Reason.Length>0?evidence.Reason:"需要二次验证";
        reason=reason+"；au=reper；"+detail;
        if(reason.Length>1024)reason=reason[..1024];if(timeout.Length>1024)timeout=timeout[..1024];
        return primary with {Outcome=AccountOutcome.TwoFactor,Evidence=evidence with {WebReview=label,Reason=reason,TimeoutDetail=timeout,IsSimulated=simulated}};
    }
}
