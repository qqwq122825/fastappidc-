namespace Node.Engine.Verification;

/// <summary>Pure seeded outcomes + artificial delay. NO login, destination or credential read.</summary>
public sealed class MockAccountVerifier : IAccountVerifier
{
    public async Task<AccountVerificationResult> VerifyAsync(AccountVerificationRequest request,CancellationToken token)
    {
        if(request.Stages is { } stages)await stages.RunAsync("账号验证",ct=>Task.Delay(request.DelayMs,ct),token);
        else await Task.Delay(request.DelayMs,token);
        var outcome=Enum.Parse<AccountOutcome>(DataFileWorkspace.MockOutcome(request.Record.LineNumber,request.Seed,request.SuccessPercent));
        return new(outcome,Evidence:MockResponseMapper.For(outcome),Au:outcome==AccountOutcome.TwoFactor?WebReviewCoordinator.TriggerAu:null);
    }
}
