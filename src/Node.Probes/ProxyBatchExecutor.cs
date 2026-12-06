using Node.Contracts;
using Node.Engine;

namespace Node.Probes;

/// <summary>Independent per-node route; bounded opt-in retries repeat only the failed stage.</summary>
public sealed class ProxyBatchExecutor : IWorkExecutor
{
    private readonly List<(ProxyPoolNode Node, GoogleProbeExecutor Executor)> entries = [];
    private readonly int retryCount;

    public ProxyBatchExecutor(ProbeRequest request, Func<ProxyPoolNode, GoogleProbeExecutor>? executorFactory = null)
    {
        RunCoordinator.Validate(request);
        retryCount = request.RetryCount;
        if (request.ProxyNodes.Count == 0) throw new ArgumentException("A proxy batch requires at least one node.");
        try
        {
            foreach (var input in request.ProxyNodes)
            {
                var single = new ProbeRequest { ProxyKind = input.ProxyKind, ProxyAddress = input.Address,
                    TimeoutSeconds = request.TimeoutSeconds, RetryCount = request.RetryCount, Username = request.Username, Password = request.Password,
                    Concurrency = 1, Count = 1, CheckExitIp = false };
                var route = GoogleProbeExecutor.ValidateProxy(single)!;
                var host = route.HostNameType == UriHostNameType.IPv6 ? "[" + route.Host.Trim('[', ']') + "]" : route.Host;
                var node = input with { Address = host + ":" + route.Port };
                entries.Add((node, executorFactory is null ? new GoogleProbeExecutor(single) : executorFactory(node)));
            }
        }
        catch { Dispose(); throw; }
    }

    public static void Validate(ProbeRequest request)
    {
        RunCoordinator.Validate(request);
        foreach (var node in request.ProxyNodes)
            GoogleProbeExecutor.ValidateProxy(new ProbeRequest { ProxyKind = node.ProxyKind, ProxyAddress = node.Address,
                Username = request.Username, Password = request.Password, TimeoutSeconds = request.TimeoutSeconds });
    }

    public async Task<WorkExecutionResult> ExecuteAsync(int index, CancellationToken cancellationToken)
    {
        if (index < 1 || index > entries.Count) throw new ArgumentOutOfRangeException(nameof(index));
        var (node, executor) = entries[index - 1];
        var google = await executor.ExecuteAsync(index, cancellationToken).ConfigureAwait(false);
        var result = google with { ProxyKind = node.ProxyKind, ProxyAddress = node.Address };
        if (google.Outcome != "Success")
            return result with { Outcome = google.Outcome is "Cancelled" or "EnvironmentLimited" ? google.Outcome : "GoogleFailed" };
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var ip = await executor.ReadExitIpAsync(cancellationToken).ConfigureAwait(false);
                return result with { ExitIp = ip, ExitAttempts = attempt };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { return result with { Outcome = "Cancelled", ExitIpError = "出口查询已取消。", ExitAttempts = attempt }; }
            catch (Exception error)
            {
                var retryable = error is OperationCanceledException or IOException or HttpRequestException;
                if (error is System.Text.Json.JsonException or InvalidDataException || error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests }) retryable = false;
                if (!retryable || attempt > retryCount)
                    return result with { Outcome = "ExitIpFailed", ExitAttempts = attempt, ExitIpError = $"Google 已返回 HTTP 200；仅出口查询失败：{GoogleProbeExecutor.DescribeFailure(error)}。出口尝试 {attempt} 次，未切换节点。" };
                try { await Task.Delay(150, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return result with { Outcome = "Cancelled", ExitAttempts = attempt, ExitIpError = "等待出口重试时已取消。" }; }
            }
        }
    }

    public void Dispose()
    {
        foreach (var entry in entries) entry.Executor.Dispose();
        entries.Clear();
    }
}
