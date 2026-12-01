namespace Node.Engine.Verification;

/// <summary>Only Apple's structured au=repair / au=secondaryAuth is routed here. Keeps primary
/// HTTP/business evidence; a review label alone never becomes password-correct/MFA-complete.
/// An explicit IDMSA verdict (sa/non-sa) may replace the primary classification.</summary>
public sealed class WebReviewCoordinator(IWebReviewVerifier reviewer)
{
    public const string TriggerAu="repair";
    public const string SecondaryAu="secondaryAuth";
    public static bool Required(AccountVerificationResult primary)
        =>string.Equals(primary.Au,TriggerAu,StringComparison.Ordinal)||string.Equals(primary.Au,SecondaryAu,StringComparison.Ordinal);

    public async Task<AccountVerificationResult> ReviewAsync(WebReviewRequest request,CancellationToken token)
    {
        var primary=request.Primary;
        token.ThrowIfCancellationRequested();if(!Required(primary))return primary;
        var evidence=primary.Evidence??new VerificationEvidence();
        var label="复核失败";var detail="Web复核失败，仍需二次验证。";var timeout=evidence.TimeoutDetail;var simulated=evidence.IsSimulated;
        var outcome=AccountOutcome.TwoFactor;
        try
        {
            var reviewed=await reviewer.ReviewAsync(request,token);
            token.ThrowIfCancellationRequested();
            if(reviewed.Reason.Length>512||!Enum.IsDefined(reviewed.Outcome))throw new InvalidDataException("Web review result exceeds contract.");
            label=reviewed.Outcome switch {WebReviewOutcome.NotConfigured=>"接口未接入",WebReviewOutcome.RequiresUserAction=>"需人工二次验证",WebReviewOutcome.Reviewed=>"已复核",_=>"复核失败"};
            detail=reviewed.Reason;
            // Only an explicit Apple password proof may replace the primary verdict.
            if(reviewed.Verdict is { } verdict&&verdict!=AccountOutcome.TwoFactor&&Enum.IsDefined(verdict))outcome=verdict;
            simulated|=reviewed.IsSimulated;
        }
        catch(RequestStageTimeoutException error) when(!token.IsCancellationRequested)
        {label="复核超时";detail="Web复核请求阶段超时，仍需二次验证。";timeout=error.Message;}
        catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
        catch(Exception error) when(error is not OutOfMemoryException)
        {token.ThrowIfCancellationRequested();} // Safe fixed reason; never persist raw exception/HTTP bodies.
        var reason=evidence.Reason.Length>0?evidence.Reason:"需要二次验证";
        reason=reason+"；au="+((primary.Au??"").Length>0?primary.Au:TriggerAu)+"；"+detail;
        if(reason.Length>1024)reason=reason[..1024];if(timeout.Length>1024)timeout=timeout[..1024];
        return primary with {Outcome=outcome,Evidence=evidence with {WebReview=label,Reason=reason,TimeoutDetail=timeout,IsSimulated=simulated}};
    }
}
