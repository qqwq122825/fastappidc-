namespace SingleProcessPreview.Contracts;

// These values describe local, non-routable simulation labels only.
// A result producer declares the action; a consumer must never infer it from UI reason text.
internal enum ReplacementAction { None, ReplaceIp, ReplaceDevice, ReplaceIpAndDevice }

// Closed set of synthetic replies. A final category implies None and has no replacement field.
// A retry applies only to the existing claim; it never consumes another input row.
internal abstract record SimulatedAttemptResult
{
    private SimulatedAttemptResult() { }

    internal sealed record Final(byte Category) : SimulatedAttemptResult;
    internal sealed record Retry(ReplacementAction Action) : SimulatedAttemptResult;
}
