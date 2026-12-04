namespace Node.Contracts;

/// <summary>Sanitized software failure, independent of the account business verdict.</summary>
public sealed record SoftwareError
{
    public string Category {get;init;}="Software";
    public string ErrorType {get;init;}="";
    public string ExceptionChain {get;init;}="";
    public int? HResult {get;init;}
    public int? NativeErrorCode {get;init;}
    public string Reason {get;init;}="";
    public string RawError {get;init;}="";
    public bool RawErrorTruncated {get;init;}
}
