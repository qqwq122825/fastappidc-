using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Node.Engine.Apple;

/// <summary>Runtime configuration for the real Apple protocol. Read once per process;
/// no credential ever enters this type.</summary>
public sealed class AppleVerificationSettings
{
    public static readonly string[] DefaultAnisetteOrigins =
    [
        "https://new.ani.sidestore.io",
        "https://mac-ani.jkcoxson.com",
        "https://ani.iloader.app",
        "https://win.ani.sidestore.io"
    ];

    /// <summary>Never null and never contains blanks: the header path falls back to the built-in
    /// endpoints instead of dereferencing whatever a caller left behind.</summary>
    public string[] AnisetteOrigins { get; init; } = DefaultAnisetteOrigins;
    /// <summary>Endpoints after dropping null/blank entries; empty means "use the built-in list".</summary>
    public string[] UsableAnisetteOrigins()
    {
        var configured = AnisetteOrigins;
        if (configured is null || configured.Length == 0) return DefaultAnisetteOrigins;
        var usable = new List<string>(configured.Length);
        foreach (var item in configured) if (!string.IsNullOrWhiteSpace(item)) usable.Add(item);
        return usable.Count > 0 ? usable.ToArray() : DefaultAnisetteOrigins;
    }
    public required string DeviceDirectory { get; init; }
    public bool ProviderDirect { get; init; } = true;
    public int HeaderReuse { get; init; } = 1;
    public Uri GsaEndpoint { get; init; } = new("https://gsa.apple.com/grandslam/GsService2");
    public Uri GsaLookup { get; init; } = new("https://gsa.apple.com/grandslam/GsService2/lookup");
    /// <summary>轮换网关（固定入口 + 账密）：配置后所有代理请求都走它，出口 IP 按会话分配。</summary>
    public AppleGatewaySettings? Gateway { get; init; }
    /// <summary>Optional extra PEM root; the host trust store stays authoritative.</summary>
    public string? ExtraCaPem { get; init; }
    public TimeSpan HeaderLifetime { get; init; } = TimeSpan.FromSeconds(240);

    public static AppleVerificationSettings FromEnvironment(string dataRoot, IReadOnlyDictionary<string, string?>? overrides = null, AppleGatewaySettings? gateway = null)
    {
        string? Read(string key) => overrides is not null && overrides.TryGetValue(key, out var value) ? value : Environment.GetEnvironmentVariable(key);
        var origins = (Read("NODE_ANISETTE_ORIGINS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var directory = Read("NODE_APPLE_DEVICES_DIR");
        var reuse = int.TryParse(Read("NODE_APPLE_HEADER_REUSE"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 1;
        var extraCa = Read("NODE_APPLE_CA_PEM");
        return new AppleVerificationSettings
        {
            AnisetteOrigins = origins.Length > 0 ? origins : DefaultAnisetteOrigins,
            DeviceDirectory = string.IsNullOrWhiteSpace(directory) ? Path.Combine(Path.GetFullPath(dataRoot), "apple-devices") : Path.GetFullPath(directory),
            ProviderDirect = !string.Equals(Read("NODE_ANISETTE_PROXY"), "task", StringComparison.OrdinalIgnoreCase),
            HeaderReuse = Math.Clamp(reuse, 1, 200),
            ExtraCaPem = string.IsNullOrWhiteSpace(extraCa) ? EmbeddedAppleRoot.Pem : extraCa,
            Gateway = gateway ?? AppleGatewaySettings.Parse(Read("NODE_PROXY_GATEWAY"))
        };
    }
}

/// <summary>A Mac model, macOS build and Apple client kit that must stay mutually consistent.</summary>
internal static class EmbeddedAppleRoot
{
    private const string ExpectedSha256 = "b0b1730ecbc7ff4505142c49f1295e6eda6bcaed7e2c68c5be91b5a11001f024";
    private const string Certificate = """
-----BEGIN CERTIFICATE-----
MIIEuzCCA6OgAwIBAgIBAjANBgkqhkiG9w0BAQUFADBiMQswCQYDVQQGEwJVUzET
MBEGA1UEChMKQXBwbGUgSW5jLjEmMCQGA1UECxMdQXBwbGUgQ2VydGlmaWNhdGlv
biBBdXRob3JpdHkxFjAUBgNVBAMTDUFwcGxlIFJvb3QgQ0EwHhcNMDYwNDI1MjE0
MDM2WhcNMzUwMjA5MjE0MDM2WjBiMQswCQYDVQQGEwJVUzETMBEGA1UEChMKQXBw
bGUgSW5jLjEmMCQGA1UECxMdQXBwbGUgQ2VydGlmaWNhdGlvbiBBdXRob3JpdHkx
FjAUBgNVBAMTDUFwcGxlIFJvb3QgQ0EwggEiMA0GCSqGSIb3DQEBAQUAA4IBDwAw
ggEKAoIBAQDkkakJH5HbHkdQ6wXtXnmELes2oldMVeyLGYne+Uts9QerIjAC6Bg+
+FAJ039BqJj50cpmnCRrEdCju+QbKsMflZ56DKRHi1vUFjczy8QPTc4UadHJGXL1
XQ7Vf1+b8iUDulWPTV0N8WQ1IxVLFVkds5T39pyez1C6wVhQZ48ItCD3y6wsIG9w
tj8BMIy3Q88PnT3zK0koGsj+zrW5DtleHNbLPbU6rfQPDgCSC7EhFi501TwN22IW
q6NxkkdTVcGvL0Gz+PvjcM3mo0xFfh9Ma1CWQYnEdGILEINBhzOKgbEwWOxaBDKM
aLOPHd5lc/9nXmW8Sdh2nzMUZaF3lMktAgMBAAGjggF6MIIBdjAOBgNVHQ8BAf8E
BAMCAQYwDwYDVR0TAQH/BAUwAwEB/zAdBgNVHQ4EFgQUK9BpR5R2Cf70a40uQKb3
R01/CF4wHwYDVR0jBBgwFoAUK9BpR5R2Cf70a40uQKb3R01/CF4wggERBgNVHSAE
ggEIMIIBBDCCAQAGCSqGSIb3Y2QFATCB8jAqBggrBgEFBQcCARYeaHR0cHM6Ly93
d3cuYXBwbGUuY29tL2FwcGxlY2EvMIHDBggrBgEFBQcCAjCBthqBs1JlbGlhbmNl
IG9uIHRoaXMgY2VydGlmaWNhdGUgYnkgYW55IHBhcnR5IGFzc3VtZXMgYWNjZXB0
YW5jZSBvZiB0aGUgdGhlbiBhcHBsaWNhYmxlIHN0YW5kYXJkIHRlcm1zIGFuZCBj
b25kaXRpb25zIG9mIHVzZSwgY2VydGlmaWNhdGUgcG9saWN5IGFuZCBjZXJ0aWZp
Y2F0aW9uIHByYWN0aWNlIHN0YXRlbWVudHMuMA0GCSqGSIb3DQEBBQUAA4IBAQBc
NplMLXi37Yyb3PN3m/J20ncwT8EfhYOFG5k9RzfyqZtAjizUsZAS2L70c5vu0mQP
y3lPNNiiPvl4/2vIB+x9OYOLUyDTOMSxv5pPCmv/K/xZpwUJfBdAVhEedNO3iyM7
R6PVbyTi69G3cN8PReEnyvFteO3ntRcXqNx+IjXKJdXZD9Zr1KIkIxH3oayPc4Fg
xhtbCS+SsvhESPBgOJ4V9T0mZyCKM2r3DYLP3uujL/lTaltkwGMzd/c6ByxW69oP
IQ7aunMZT7XZNn/Bh1XZp5m5MkL72NVxnn6hUrcbvZNCJBIqxw8dtk2cXmPIS4AX
UKqK1drk/NAJBzewdXUh
-----END CERTIFICATE-----
""";

    public static string Pem { get; } = Verify();

    private static string Verify()
    {
        using var certificate = X509Certificate2.CreateFromPem(Certificate);
        var actual = Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant();
        if (!string.Equals(actual, ExpectedSha256, StringComparison.Ordinal))
            throw new CryptographicException("Embedded Apple root certificate fingerprint does not match.");
        return Certificate;
    }
}
public sealed record AppleDeviceProfile(string Model, string ClientInfo, string UserAgent)
{
    private const string OperatingSystem = "Mac OS X;14.4.1;23E224";
    public const string OperatingSystemVersion = "macOS 14.4.1 (23E224)";
    private const string Kit = "<com.apple.AuthKit/1 (com.apple.akd/1.0)>";
    public const string DefaultUserAgent = "akd/1.0 CFNetwork/1494.0.7 Darwin/23.4.0";

    // Match fastappid3's Sonoma profile but only allocate MacBook identities.
    // Existing provisioned profiles are parsed as-is and are never rewritten.
    private static readonly string[] Models =
    [
        "MacBookPro15,1", "MacBookPro16,1"
    ];

    public static AppleDeviceProfile Create()
    {
        var model = Models[Random.Shared.Next(Models.Length)];
        return new AppleDeviceProfile(model, $"<{model}> <{OperatingSystem}> {Kit}", DefaultUserAgent);
    }

    public static AppleDeviceProfile Parse(string? json)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var stored = JsonSerializer.Deserialize<AppleDeviceProfile>(json);
                if (stored is { Model.Length: > 0 and <= 64, ClientInfo.Length: > 0 and <= 512, UserAgent.Length: > 0 and <= 512 }
                    && stored.ClientInfo.Contains('\n') == false && stored.ClientInfo.Contains('\r') == false)
                    return stored;
            }
            catch (JsonException) { }
        }
        return Create();
    }
}

/// <summary>Per-slot Anisette identity plus the model profile, persisted beside the device state.</summary>
public sealed class AppleDeviceIdentity
{
    public required string Identifier { get; set; }
    public string? AdiPb { get; set; }
    public required AppleDeviceProfile Profile { get; init; }
    public string DeviceId { get; init; } = "";
}

public sealed class AppleDeviceStateStore
{
    private readonly string root;
    private readonly object sync = new();
    private readonly Dictionary<string,AppleDeviceIdentity> identityCache=new(StringComparer.Ordinal);
    private readonly KeyedMonitor slotGates=new();
    private readonly Lazy<DeviceLifetimeStore> lifetimes;
    internal DeviceLifetimeStore Lifetimes=>lifetimes.Value;
    public string LifecycleDatabasePath=>Path.Combine(root,"device-lifetimes.sqlite");
    public (long Writes,long Transactions) LifecycleMetrics=>lifetimes.IsValueCreated?lifetimes.Value.Metrics:(0,0);
    public AppleDeviceStateStore(string directory)
    {
        root=Path.GetFullPath(directory);Directory.CreateDirectory(root);
        lifetimes=new(()=>new DeviceLifetimeStore(LifecycleDatabasePath));
    }
    public string Root => root;

    public static string SlotName(int workerSlot) => workerSlot < 0 ? "shared" : "slot-" + workerSlot.ToString(CultureInfo.InvariantCulture);

    /// <summary>Returns persisted worker slots without opening or parsing device material.
    /// The registrar calls this once, lazily, so an EXE restart can reuse provisioned
    /// devices even when the new task has a smaller effective worker count.</summary>
    public string[] ExistingSlots()
    {
        {
            return Directory.EnumerateDirectories(root, "slot-*", SearchOption.TopDirectoryOnly)
                .Select(path => (Path: path, Name: Path.GetFileName(path)))
                .Select(item => (item.Path, item.Name, Number: int.TryParse(item.Name.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : -1))
                .Where(item => item.Number is >= 0 and <= 8191
                    && File.Exists(Path.Combine(item.Path, "anisette-v3.json"))
                    && File.Exists(Path.Combine(item.Path, "device-profile.json")))
                .OrderBy(item => item.Number)
                .Select(item => item.Name)
                .ToArray();
        }
    }

    public IReadOnlyList<(string Slot,bool Provisioned)> InventorySlots()
    {
        {
            var result=new List<(string,bool)>();
            foreach(var path in Directory.EnumerateDirectories(root,"slot-*",SearchOption.TopDirectoryOnly))
            {
                var name=Path.GetFileName(path);
                using var slotLease=slotGates.Enter(name);
                if(!int.TryParse(name.AsSpan(5),NumberStyles.None,CultureInfo.InvariantCulture,out var number)||number<0)continue;
                try{if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)continue;}catch(Exception error)when(error is DirectoryNotFoundException or FileNotFoundException){continue;}
                var ready=false;var identity=Path.Combine(path,"anisette-v3.json");
                try
                {
                    if(File.Exists(identity)&&File.Exists(Path.Combine(path,"device-profile.json")))
                    {
                        using var doc=JsonDocument.Parse(ReadAllText(identity));var data=doc.RootElement;
                        ready=data.TryGetProperty("identifier",out var id)&&id.ValueKind==JsonValueKind.String&&TryDecodeIdentifier(id.GetString()??"",out _)&&
                            data.TryGetProperty("adi_pb",out var adi)&&adi.ValueKind==JsonValueKind.String&&adi.GetString() is {Length:>0 and <=8192} value&&Convert.FromBase64String(value).Length>0;
                    }
                }
                catch(Exception error)when(error is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidDataException){ }
                if(ready)LoadOrCreate(name);
                result.Add((name,ready));
            }
            return result.OrderBy(item=>int.TryParse(item.Item1.AsSpan(5),NumberStyles.None,CultureInfo.InvariantCulture,out var slot)?slot:0).ToArray();
        }
    }

    private string SlotDirectory(string slot)
    {
        if (slot.Length is 0 or > 32 || slot.Any(ch => !char.IsLetterOrDigit(ch) && ch is not '-' and not '_'))
            throw new ArgumentException("Invalid device slot name.", nameof(slot));
        var path = Path.Combine(root, slot);
        Directory.CreateDirectory(path);
        return path;
    }

    private string IdentityPath(string slot) => Path.Combine(SlotDirectory(slot), "anisette-v3.json");
    private string ProfilePath(string slot) => Path.Combine(SlotDirectory(slot), "device-profile.json");

    /// <summary>Loads or creates the slot identity. A new identity has no adi_pb yet, so the
    /// caller must provision it before asking for public headers.</summary>
    public AppleDeviceIdentity LoadOrCreate(string slot)
    {
        using(slotGates.Enter(slot))
        {
            lock(sync)if(identityCache.TryGetValue(slot,out var cached))return cached;
            var profile = AppleDeviceProfile.Parse(File.Exists(ProfilePath(slot)) ? ReadAllText(ProfilePath(slot)) : null);
            if (!File.Exists(ProfilePath(slot))) WriteAtomic(ProfilePath(slot), JsonSerializer.Serialize(profile));
            if (File.Exists(IdentityPath(slot)))
            {
                try
                {
                    using var document = JsonDocument.Parse(ReadAllText(IdentityPath(slot)));
                    var rootElement = document.RootElement;
                    var identifier = rootElement.TryGetProperty("identifier", out var id) ? id.GetString() : null;
                    var adiPb = rootElement.TryGetProperty("adi_pb", out var adi) && adi.ValueKind == JsonValueKind.String ? adi.GetString() : null;
                    if (identifier is { Length: > 0 } && TryDecodeIdentifier(identifier, out var raw))
                    {
                        var loaded=new AppleDeviceIdentity
                        {
                            Identifier = identifier,
                            AdiPb = adiPb,
                            Profile = profile,
                            DeviceId = new Guid(raw).ToString().ToUpperInvariant()
                        };
                        lock(sync)identityCache[slot]=loaded;return loaded;
                    }
                }
                catch (Exception error) when (error is JsonException or InvalidDataException or FormatException) { }
            }
            var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
            var created = new AppleDeviceIdentity
            {
                Identifier = Convert.ToBase64String(bytes),
                Profile = profile,
                DeviceId = new Guid(bytes).ToString().ToUpperInvariant()
            };
            Save(slot, created);
            return created;
        }
    }

    public void Save(string slot, AppleDeviceIdentity identity)
    {
        using(slotGates.Enter(slot))
        {
            var payload = JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["schema"] = "1",
                ["identifier"] = identity.Identifier,
                ["adi_pb"] = identity.AdiPb
            });
            WriteAtomic(IdentityPath(slot), payload);
            lock(sync)identityCache[slot]=identity;
        }
    }

    public void Delete(string slot)
    {
        if (slot.Length is 0 or > 32 || slot.Any(ch => !char.IsLetterOrDigit(ch) && ch is not '-' and not '_'))
            throw new ArgumentException("Invalid device slot name.", nameof(slot));
        using(slotGates.Enter(slot))
        {
            var path=Path.GetFullPath(Path.Combine(root,slot));
            if(!path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Device slot escaped root.");
            if(Directory.Exists(path))Directory.Delete(path,true);
            lock(sync)identityCache.Remove(slot);
        }
    }

    public static bool TryDecodeIdentifier(string identifier, out byte[] value)
    {
        value = [];
        if (identifier.Length is 0 or > 128) return false;
        try
        {
            value = Convert.FromBase64String(identifier);
            return value.Length == 16;
        }
        catch (FormatException) { return false; }
    }

    private static string ReadAllText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is 0 or > 65536) throw new InvalidDataException("Device state size invalid.");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        return reader.ReadToEnd();
    }

    private static void WriteAtomic(string path, string text)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, text, new UTF8Encoding(false));
            File.Move(temporary, path, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
        }
    }
}
