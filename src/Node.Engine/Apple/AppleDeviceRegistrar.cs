using System.Diagnostics;
using Node.Engine.Verification;

namespace Node.Engine.Apple;

/// <summary>Persistent per-slot device: one Anisette identity + provisioning + public headers.
/// Registration does NOT touch Apple credentials and does not rent anything from Apple.</summary>
public sealed class AppleDeviceRegistrar : IDeviceRegistrar
{
    private readonly AppleAnisetteClient anisette;
    private readonly object sync = new();
    private readonly Dictionary<int, string> workerSlots = [];
    private readonly Queue<string> reusableSlots = [];
    private readonly HashSet<string> knownSlots = new(StringComparer.Ordinal);
    private bool slotsLoaded;
    private int nextSlot;

    public AppleDeviceRegistrar(AppleAnisetteClient anisette)
        => this.anisette = anisette ?? throw new ArgumentNullException(nameof(anisette));

    private string ResolveSlot(int workerSlot)
    {
        lock (sync)
        {
            if (workerSlots.TryGetValue(workerSlot, out var assigned)) return assigned;
            if (!slotsLoaded)
            {
                foreach (var slot in anisette.Store.ExistingSlots())
                {
                    reusableSlots.Enqueue(slot);
                    knownSlots.Add(slot);
                }
                slotsLoaded = true;
            }
            string selected;
            if (!reusableSlots.TryDequeue(out selected!))
            {
                do selected = AppleDeviceStateStore.SlotName(nextSlot++);
                while (knownSlots.Contains(selected));
                knownSlots.Add(selected);
            }
            workerSlots.Add(workerSlot, selected);
            return selected;
        }
    }

    public async Task<RegisteredDevice> RegisterAsync(DeviceRegistrationRequest request, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);
        var slot = ResolveSlot(request.WorkerSlot);
        var identity = anisette.Store.LoadOrCreate(slot);
        var route = request.PublicHeadersThroughProxy ? AppleProxyRoute.Parse(request.ProxyAddress) : null;
        var headers = request.Stages is null
            ? await anisette.GetHeadersAsync(slot, identity, route, token).ConfigureAwait(false)
            : await request.Stages.RunAsync("设备注册/公共头",ct=>anisette.GetHeadersAsync(slot,identity,route,ct),token).ConfigureAwait(false);
        return new RegisteredDevice(identity.DeviceId, DateTimeOffset.UtcNow,
            new AppleDeviceContext(slot, identity.Profile, headers, Stopwatch.GetTimestamp(), request.ProxyAddress,
                request.PublicHeadersThroughProxy, request.PublicHeaderReuse),
            identity.Profile.Model, AppleDeviceProfile.OperatingSystemVersion);
    }

    public Task RetireAsync(RegisteredDevice device, CancellationToken token)
    {
        // The slot identity is persisted on purpose: a healthy device is reused, not rotated.
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task RebindProxyAsync(RegisteredDevice device,string proxyAddress,CancellationToken token)
        =>device.State is AppleDeviceContext context?context.RebindProxyAsync(anisette,proxyAddress,token):Task.CompletedTask;

    public Task DeleteAsync(RegisteredDevice device,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(device.State is AppleDeviceContext context)anisette.Store.Delete(context.Slot);
        return Task.CompletedTask;
    }

    public Task DiscardRegistrationAsync(DeviceRegistrationRequest request,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        anisette.Store.Delete(ResolveSlot(request.WorkerSlot));
        return Task.CompletedTask;
    }
}
