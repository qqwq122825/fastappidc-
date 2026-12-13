using Node.Engine.Apple;
using Node.Engine.Verification;

// Worker 用的 Transport：和 AppleGsaVerifier.Session 一样，网关模式下换成带凭据的会话路由
internal sealed class WorkerTransport(AppleGatewaySettings? gateway) : IAccountVerifierTransport
{
    public List<string> AppleCalls = [], AnisetteCalls = [];
    private HttpClient Build(string address)
    {
        var route = gateway is not null && gateway.Matches(address)
            ? gateway.RouteForSession("w1")
            : AppleProxyRoute.Parse(address);
        return AppleHttp.Create(route, null, TimeSpan.FromSeconds(10));
    }
    public HttpClient Anisette(string proxyAddress) { AnisetteCalls.Add(proxyAddress); return Build(proxyAddress); }
    public HttpClient Apple(string proxyAddress) { AppleCalls.Add(proxyAddress); return Build(proxyAddress); }
}

