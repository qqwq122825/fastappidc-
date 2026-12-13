using Node.Engine;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Node.Contracts;

namespace Node.Host;

/// <summary>Fixed-directory per-owner plaintext JSON; no account/result/log data moved. DPAPI is read only for legacy migration.</summary>
public sealed class ProxyApiSettingsStore
{
    private readonly KeyedMonitor ownerGates=new();
    private readonly string directory;
    private readonly string legacyDirectory;
    private readonly string portableDirectory;
    public string DirectoryPath=>directory;
    public static string DefaultDirectory=>OperatingSystem.IsWindows()?@"C:\DataVerifier\settings":Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DataVerifier","settings");
    /// <summary>改名前的设置目录（C:\NodeController\settings）：只读导入一次，不删除旧文件。</summary>
    private static string LegacyDirectory=>OperatingSystem.IsWindows()?@"C:\NodeController\settings":Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"NodeController","settings");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public ProxyApiSettingsStore()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("NODE_DATA_DIR");
        var configuredSettings=Environment.GetEnvironmentVariable("NODE_SETTINGS_DIR");
        portableDirectory=Path.Combine(Path.GetFullPath(string.IsNullOrWhiteSpace(configuredRoot)?Path.Combine(AppContext.BaseDirectory,"data"):configuredRoot),"settings");
        // Explicit overrides isolate fixtures/deployments. Normal Windows desktop uses C:\DataVerifier.
        directory=Path.GetFullPath(!string.IsNullOrWhiteSpace(configuredSettings)?configuredSettings:!string.IsNullOrWhiteSpace(configuredRoot)?portableDirectory:DefaultDirectory);
        legacyDirectory=string.IsNullOrWhiteSpace(configuredRoot)?LegacyDirectory:portableDirectory;
    }

    public static void Validate(ProxyApiSettings settings, bool requireUrl = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if(settings.ListenPort is <1024 or >65535)throw new ArgumentException("服务端口必须为1024..65535；本地和外部共用该端口。");
        if(settings.StartRow is <0 or >int.MaxValue)throw new ArgumentException("开始行号必须为0..2147483647。");
        if(settings.PublicHeaderReuse is <1 or >1000000||settings.ProxyMaxUses is <0 or >1000000||settings.DeviceMaxUses<1||settings.DeviceCooldownSeconds is <0 or >3600)throw new ArgumentException("公共头/入口/设备次数或冷却参数超出范围。");
        if (settings.ProxyKind != ProxyKind.Socks5) throw new ArgumentException("当前节点协议固定为 SOCKS5。");
        if (settings.Concurrency is <1 or >8192) throw new ArgumentException("并发必须为1..8192。");
        if (settings.RetryCount is < 0 or > 5) throw new ArgumentException("重试次数必须为 0..5（额外尝试次数）。");
        if (settings.TimeoutSeconds is < 1 or > 60) throw new ArgumentException("单次超时必须为 1..60 秒。");
        if (settings.SourceUrl is null || settings.SourceUrl.Length > 4096) throw new ArgumentException("API 地址无效或超出长度上限。");
        if (string.IsNullOrWhiteSpace(settings.SourceUrl))
        {
            if (requireUrl) throw new ArgumentException("请先填写代理提取 API 地址。");
            return;
        }
        // Saving is intentionally syntax-agnostic. The test/extraction path performs the
        // real HTTP request and reports the provider response instead of rejecting a new API format here.
    }

    public ProxyApiSettings Load(string owner)
    {
        using(ownerGates.Enter(owner))
        {
            var path = FilePath(owner);
            if (File.Exists(path)) return ReadSettings(File.ReadAllBytes(path));
            foreach(var oldDirectory in new[]{portableDirectory,legacyDirectory}.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var oldJson=Path.Combine(oldDirectory,OwnerFileName(owner)+".json");
                if(!string.Equals(oldJson,path,StringComparison.OrdinalIgnoreCase)&&File.Exists(oldJson))
                {var migrated=ReadSettings(File.ReadAllBytes(oldJson));Save(owner,migrated);return migrated;}
            }
            var legacy = Path.Combine(legacyDirectory, OwnerFileName(owner) + ".bin");
            if (!File.Exists(legacy)) return new ProxyApiSettings();
            if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("旧DPAPI配置只能在Windows迁移。");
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
        using(ownerGates.Enter(owner))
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
    // 盐值保持旧名：改了会让历史 .bin 配置无法解密迁移。
    private static byte[] Entropy(string owner) => SHA256.HashData(Encoding.UTF8.GetBytes("NodeController.ProxyApiSettings.v1|" + owner));
}
