namespace Node.Contracts;
public sealed record ProxyConnectivityStep(string Stage,string Outcome,double DurationMs,string Detail);
public sealed record ProxyConnectivityResult
{
    public string Outcome {get;init;}="";
    public string ProxyAddress {get;init;}="";
    public int? GoogleStatus {get;init;}
    public string GoogleOutcome {get;init;}="";
    public string ExitIp {get;init;}="";
    public string ExitOutcome {get;init;}="";
    public string Message {get;init;}="";
    public List<ProxyConnectivityStep> Steps {get;init;}=[];
}
