using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Node.Contracts;

namespace Node.Engine;

public sealed record WorkExecutionResult
{
    public string Outcome { get; init; } = "Success";
    public int? StatusCode { get; init; }
    public string Error { get; init; } = "";
    public ProxyKind ProxyKind { get; init; }
    public string ProxyAddress { get; init; } = "";
    public string ExitIp { get; init; } = "";
    public string ExitIpError { get; init; } = "";
    public int GoogleAttempts { get; init; }
    public int ExitAttempts { get; init; }
}

public interface IWorkExecutor : IDisposable
{
    Task<WorkExecutionResult> ExecuteAsync(int index, CancellationToken cancellationToken);
}

public interface IExitIpReader
{
    Task<string> ReadExitIpAsync(CancellationToken cancellationToken);
}

/// <summary>One bounded batch per process; network async concurrency is independent of CPU parallelism.</summary>
public sealed class RunCoordinator : IDisposable
{
    private readonly object sync = new();
    private readonly Func<ProbeRequest, IWorkExecutor> factory;
    private readonly Dictionary<string, (string Fingerprint, RunData Data)> history = new(StringComparer.Ordinal);
    private RunData? current;

    public RunCoordinator(Func<ProbeRequest, IWorkExecutor> factory) => this.factory = factory;

    public static void Validate(ProbeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.RunId) || request.RunId.Length > 64 ||
            request.RunId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("RunId must contain 1..64 ASCII letters, digits, '-' or '_'.");
        if (request.Count < 1) throw new ArgumentOutOfRangeException(nameof(request.Count), "Count must be positive.");
        if (request.Concurrency < 1 || request.Concurrency > request.Count)
            throw new ArgumentOutOfRangeException(nameof(request.Concurrency), "Concurrency must be 1..Count.");
        if (request.TimeoutSeconds is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(request.TimeoutSeconds), "TimeoutSeconds must be 1..60.");
        if (request.RetryCount is < 0 or > 5)
            throw new ArgumentOutOfRangeException(nameof(request.RetryCount), "RetryCount must be 0..5 extra attempts.");
        if (!Enum.IsDefined(request.ProxyKind)) throw new ArgumentException("Unsupported proxy kind.");
        if (request.Username is null || request.Password is null || request.ProxyAddress is null ||
            request.Username.Length > 256 || request.Password.Length > 1024 || request.ProxyAddress.Length > 1024)
            throw new ArgumentException("Invalid proxy fields.");
        if (request.ProxyNodes is null ||
            request.ProxyNodes.Count > 0 && request.ProxyNodes.Count != request.Count)
            throw new ArgumentException("ProxyNodes must contain exactly Count nodes, or be empty for a single-route batch.");
        if (request.ProxyNodes.Any(node => node is null || node.ProxyKind is not (ProxyKind.Http or ProxyKind.Socks5) ||
            string.IsNullOrWhiteSpace(node.Address) || node.Address.Length > 1024))
            throw new ArgumentException("Each batch node needs an HTTP or SOCKS5 proxy address.");
    }

    public RunSnapshot? Replay(ProbeRequest request)
    {
        Validate(request);
        request = Freeze(request);
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
        lock (sync)
        {
            if (!history.TryGetValue(request.RunId, out var previous)) return null;
            if (previous.Fingerprint != fingerprint) throw new InvalidOperationException("RunId already used with different parameters.");
            return ToSnapshot(previous.Data);
        }
    }

    public RunSnapshot Start(ProbeRequest request)
    {
        Validate(request);
        request = Freeze(request);
        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
        lock (sync)
        {
            if (history.TryGetValue(request.RunId, out var existing))
            {
                if (existing.Fingerprint != fingerprint) throw new InvalidOperationException("RunId already used with different parameters.");
                return ToSnapshot(existing.Data);
            }
            if (current is { Finished: false }) throw new InvalidOperationException("A network batch is already running.");
            if (history.Count >= 128) throw new InvalidOperationException("Session history limit reached; restart the backend before creating more batches.");
            // Construct before mutating state: invalid route configuration never starts a batch.
            var executor = factory(request);
            var data = new RunData(request, executor);
            current = data;
            history.Add(request.RunId, (fingerprint, data));
            AddLog(data, $"Batch started: {request.Count} request(s), concurrency {request.Concurrency}, host PID {Environment.ProcessId}.");
            data.Work = Task.Run(() => ExecuteBatchAsync(data));
            return ToSnapshot(data);
        }
    }

    public RunSnapshot? Snapshot() { lock (sync) return current is null ? null : ToSnapshot(current); }

    public RunSnapshot? Cancel()
    {
        lock (sync)
        {
            if (current is null) return null;
            if (!current.Finished)
            {
                current.State = "Cancelling";
                AddLog(current, "Cancellation requested; queued work will not start.");
                // Cancellation callbacks can finish the whole batch synchronously.
                // Publish Cancelling BEFORE callbacks so terminal Cancelled is never overwritten.
                current.Cancellation.Cancel();
            }
            return ToSnapshot(current);
        }
    }

    private async Task ExecuteBatchAsync(RunData data)
    {
        try
        {
            var queue = Channel.CreateBounded<int>(new BoundedChannelOptions(40)
            { SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
            // Start consumers alongside the producer: pre-filling the bounded channel
            // before starting readers would deadlock batches larger than its capacity.
            async Task ProduceAsync()
            {
                try
                {
                    for (var offset = 0; offset < data.Count; offset++)
                        await queue.Writer.WriteAsync(offset + 1).ConfigureAwait(false);
                }
                finally { queue.Writer.TryComplete(); }
            }
            var producer = ProduceAsync();
            var ready = 0;
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var workers = Enumerable.Range(0, data.Concurrency).Select(async _ =>
            {
                if (Interlocked.Increment(ref ready) == data.Concurrency) release.TrySetResult();
                await release.Task.ConfigureAwait(false);
                await foreach (var index in queue.Reader.ReadAllAsync())
                {
                    long start;
                    lock (sync)
                    {
                        data.Pending--;
                        if (data.Cancellation.IsCancellationRequested || data.Limited)
                        {
                            data.Results.Add(new ProbeResult { Index = index, HostPid = Environment.ProcessId,
                                ProxyKind = data.Route(index).ProxyKind, ProxyAddress = data.Route(index).Address,
                                Outcome = "Cancelled", Error = data.Limited ? "Stopped after upstream limitation." : "Cancelled before sending." });
                            continue;
                        }
                        data.InFlight++;
                        data.Peak = Math.Max(data.Peak, data.InFlight);
                        start = Stopwatch.GetTimestamp();
                    }
                    WorkExecutionResult result;
                    try { result = await data.Executor.ExecuteAsync(index, data.Cancellation.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException)
                    { result = new WorkExecutionResult { Outcome = "Cancelled", Error = "Request cancelled." }; }
                    catch (Exception)
                    { result = new WorkExecutionResult { Outcome = "Failed", Error = "Unexpected executor failure." }; }
                    var end = Stopwatch.GetTimestamp();
                    lock (sync)
                    {
                        data.InFlight--;
                        if (result.Outcome == "EnvironmentLimited") data.Limited = true;
                        data.Results.Add(new ProbeResult { Index = index, HostPid = Environment.ProcessId,
                            Outcome = result.Outcome, StatusCode = result.StatusCode, Error = result.Error,
                            ProxyKind = result.ProxyAddress.Length > 0 ? result.ProxyKind : data.Route(index).ProxyKind,
                            ProxyAddress = result.ProxyAddress.Length > 0 ? result.ProxyAddress : data.Route(index).Address,
                            ExitIp = result.ExitIp, ExitIpError = result.ExitIpError,
                            GoogleAttempts = result.GoogleAttempts, ExitAttempts = result.ExitAttempts,
                            StartTicks = start, EndTicks = end,
                            ElapsedMs = (long)Stopwatch.GetElapsedTime(start, end).TotalMilliseconds });
                        AddLog(data, $"Request {index}: {result.Outcome}; HTTP {(result.StatusCode?.ToString() ?? "n/a")}.");
                    }
                }
            }).ToArray();
            await Task.WhenAll(workers.Append(producer)).ConfigureAwait(false);
            if (data.CheckExitIp && !data.Cancellation.IsCancellationRequested &&
                data.Results.All(r => r.Outcome == "Success") && data.Executor is IExitIpReader exitReader)
            {
                lock (sync) { data.State = "CheckingExitIp"; AddLog(data, "Checking exit IP through the identical selected route (api.ipify.org)."); }
                try
                {
                    var ip = await exitReader.ReadExitIpAsync(data.Cancellation.Token).ConfigureAwait(false);
                    lock (sync) data.ExitIp = ip;
                }
                catch (OperationCanceledException) { lock (sync) data.ExitIpError = "Exit IP request cancelled."; }
                catch (Exception) { lock (sync) data.ExitIpError = "Exit IP service unavailable on the selected route."; }
            }
        }
        catch (Exception)
        {
            lock (sync)
            {
                AddLog(data, "Batch failed before all workers completed.");
                var completed = data.Results.Select(r => r.Index).ToHashSet();
                for (var offset = 0; offset < data.Count; offset++)
                {
                    var index = offset + 1;
                    if (!completed.Contains(index)) data.Results.Add(new ProbeResult { Index = index,
                        ProxyKind = data.Route(index).ProxyKind, ProxyAddress = data.Route(index).Address,
                        HostPid = Environment.ProcessId, Outcome = "Failed", Error = "Batch execution failed." });
                }
                data.InFlight = 0; data.Pending = 0;
            }
        }
        finally
        {
            data.Executor.Dispose();
            lock (sync)
            {
                data.Finished = true;
                data.Watch.Stop();
                data.State = data.Cancellation.IsCancellationRequested ? "Cancelled" :
                    data.Limited ? "EnvironmentLimited" : data.Results.All(r => r.Outcome == "Success") ? "Completed" : "Failed";
                AddLog(data, $"Batch ended: {data.State}; observed network peak {data.Peak}.");
            }
        }
    }

    private static void AddLog(RunData data, string message)
    {
        if (data.Logs.Count == 1000) data.Logs.RemoveAt(0);
        data.Logs.Add($"{DateTimeOffset.Now:HH:mm:ss} {message}");
    }

    private static string RouteLabel(ProbeRequest request)
    {
        if (request.ProxyNodes.Count > 0) return $"Proxy batch · {request.ProxyNodes.Count} node(s)";
        if (request.ProxyKind == ProxyKind.Direct) return "Direct";
        var scheme = request.ProxyKind == ProxyKind.Http ? "http" : "socks5";
        var value = request.ProxyAddress.Contains("://", StringComparison.Ordinal) ? request.ProxyAddress : scheme + "://" + request.ProxyAddress;
        return Uri.TryCreate(value, UriKind.Absolute, out var route) ? $"{request.ProxyKind} · 入口 {route.Host}:{route.Port}" : request.ProxyKind.ToString();
    }

    private static string RouteAddress(ProbeRequest request)
    {
        if (request.ProxyNodes.Count > 0) return "";
        if (request.ProxyKind == ProxyKind.Direct) return "";
        var scheme = request.ProxyKind == ProxyKind.Http ? "http" : "socks5";
        var value = request.ProxyAddress.Contains("://", StringComparison.Ordinal) ? request.ProxyAddress : scheme + "://" + request.ProxyAddress;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var route)) return "";
        var host = route.HostNameType == UriHostNameType.IPv6 ? "[" + route.Host.Trim('[', ']') + "]" : route.Host;
        return host + ":" + route.Port;
    }

    private static RunSnapshot ToSnapshot(RunData d) => new()
    {
        ProxyNodes = d.ProxyNodes.Select(node => node with { }).ToList(),
        RunId = d.RunId, State = d.State, HostPid = Environment.ProcessId,
        Concurrency = d.Concurrency, RetryCount = d.RetryCount, TimeoutSeconds = d.TimeoutSeconds, Total = d.Count, Pending = d.Pending,
        InFlight = d.InFlight, PeakInFlight = d.Peak,
        Succeeded = d.Results.Count(r => r.Outcome == "Success"),
        Failed = d.Results.Count(r => r.Outcome is not "Success" and not "Cancelled"),
        Cancelled = d.Results.Count(r => r.Outcome == "Cancelled"),
        ElapsedMs = d.Watch.ElapsedMilliseconds, ProxyLabel = d.ProxyLabel, ProxyKind = d.ProxyKind, ProxyAddress = d.ProxyAddress,
        ExitIp = d.ExitIp, ExitIpError = d.ExitIpError,
        Results = d.Results.OrderBy(r => r.Index).ToList(), Logs = [.. d.Logs]
    };

    public void Dispose()
    {
        lock (sync)
        {
            foreach (var entry in history.Values) entry.Data.Cancellation.Cancel();
        }
    }

    private static ProbeRequest Freeze(ProbeRequest request) => request with
    { ProxyNodes = request.ProxyNodes.Select(node => node with { }).ToList() };

    private sealed class RunData(ProbeRequest request, IWorkExecutor executor)
    {
        public readonly string RunId = request.RunId;
        public readonly int Count = request.Count;
        public readonly int Concurrency = request.Concurrency;
        public readonly int RetryCount = request.RetryCount, TimeoutSeconds = request.TimeoutSeconds;
        public readonly bool CheckExitIp = request.CheckExitIp;
        public readonly string ProxyLabel = RouteLabel(request);
        public readonly ProxyKind ProxyKind = request.ProxyKind;
        public readonly string ProxyAddress = RouteAddress(request);
        public readonly List<ProxyPoolNode> ProxyNodes = request.ProxyNodes.Select(node => node with { }).ToList();
        public ProxyPoolNode Route(int index) => ProxyNodes.Count > 0 ? ProxyNodes[index - 1] :
            new ProxyPoolNode { ProxyKind = ProxyKind, Address = ProxyAddress };
        public readonly IWorkExecutor Executor = executor;
        public readonly CancellationTokenSource Cancellation = new();
        public readonly Stopwatch Watch = Stopwatch.StartNew();
        public readonly List<ProbeResult> Results = [];
        public readonly List<string> Logs = [];
        public Task? Work;
        public int Pending = request.Count, InFlight, Peak;
        public bool Finished, Limited;
        public string State = "Running", ExitIp = "", ExitIpError = "";
    }
}
