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
        var headers = await anisette.GetHeadersAsync(slot, identity, route, token).ConfigureAwait(false);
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
}
