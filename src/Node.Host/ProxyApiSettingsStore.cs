using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Node.Contracts;
using Node.Probes;

namespace Node.Host;

/// <summary>Portable per-owner plaintext JSON. DPAPI is read only for legacy migration.</summary>
public sealed class ProxyApiSettingsStore
{
    private readonly object sync = new();
    private readonly string directory;
    private readonly string legacyDirectory;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public ProxyApiSettingsStore()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("NODE_DATA_DIR");
        var portable = string.IsNullOrWhiteSpace(configuredRoot);
        var root = string.IsNullOrWhiteSpace(configuredRoot) ? Path.Combine(AppContext.BaseDirectory, "data") : configuredRoot;
        directory = Path.Combine(Path.GetFullPath(root), "settings");
        legacyDirectory = portable
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NodeController", "settings")
            : directory;
    }

    public static void Validate(ProxyApiSettings settings, bool requireUrl = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.ProxyKind != ProxyKind.Socks5) throw new ArgumentException("当前节点协议固定为 SOCKS5。");
        if(settings.RegistrationConcurrency is <1 or >256||settings.HeaderConcurrency is <1 or >256)throw new ArgumentException("注册和公共头准备并发必须为1..256。");
        if (settings.Concurrency < 1) throw new ArgumentException("并发必须为正整数。");
        if (settings.RetryCount is < 0 or > 5) throw new ArgumentException("重试次数必须为 0..5（额外尝试次数）。");
        if (settings.TimeoutSeconds is < 1 or > 60) throw new ArgumentException("单次超时必须为 1..60 秒。");
        if (settings.SourceUrl is null || settings.SourceUrl.Length > 4096) throw new ArgumentException("API 地址无效或超出长度上限。");
        if (string.IsNullOrWhiteSpace(settings.SourceUrl))
        {
            if (requireUrl) throw new ArgumentException("请先填写代理提取 API 地址。");
            return;
        }
        ProxyPoolService.ValidateSource(settings.SourceUrl);
    }

    public ProxyApiSettings Load(string owner)
    {
        lock (sync)
        {
            var path = FilePath(owner);
            if (File.Exists(path)) return ReadSettings(File.ReadAllBytes(path));
            var legacy = Path.Combine(legacyDirectory, OwnerFileName(owner) + ".bin");
            if (!File.Exists(legacy)) return new ProxyApiSettings();
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(legacy), Entropy(owner), DataProtectionScope.CurrentUser);
            try
            {
                var settings = ReadSettings(bytes);
                Save(owner, settings); // Leave the pristine legacy .bin unchanged.
                return settings;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    public void Save(string owner, ProxyApiSettings settings)
    {
        Validate(settings);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions);
        lock (sync)
        {
            Directory.CreateDirectory(directory);
            var path = FilePath(owner);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllBytes(temporary, bytes); File.Move(temporary, path, overwrite: true); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    private static ProxyApiSettings ReadSettings(byte[] bytes)
    {
        var settings = JsonSerializer.Deserialize<ProxyApiSettings>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Saved settings are empty.");
        settings = settings with { ProxyKind = ProxyKind.Socks5 };
        Validate(settings); return settings;
    }
    private static string OwnerFileName(string owner) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner)));
    private string FilePath(string owner) => Path.Combine(directory, OwnerFileName(owner) + ".json");
    private static byte[] Entropy(string owner) => SHA256.HashData(Encoding.UTF8.GetBytes("NodeController.ProxyApiSettings.v1|" + owner));
}
