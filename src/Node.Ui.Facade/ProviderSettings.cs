using System.Text.Json;
using System.Text.Json.Serialization;
using Node.Contracts;
using Node.Contracts.Ui;

namespace Node.Ui.Facade;

/// <summary>
/// 代理与任务设置。字段与宿主那边的 <see cref="ProxyApiSettings"/> 保持一致，
/// 便于日后替换来源；离线实现只保存与校验，不发起任何外部提取。
/// </summary>
public sealed class ProviderSettings
{
    public string SourceUrl { get; set; } = "";
    /// <summary>socks5 / http；离线只记录选择。</summary>
    public string ProxyKind { get; set; } = "socks5";
    public int Concurrency { get; set; } = 20;
    public bool LowIpMode { get; set; } = true;
    public int RetryCount { get; set; }
    public int TimeoutSeconds { get; set; } = 15;
    public bool PublicHeadersThroughProxy { get; set; } = true;
    public int PublicHeaderReuse { get; set; } = 15;
    public int DeviceMaxUses { get; set; } = 100;
    public int DeviceCooldownSeconds { get; set; }
    public bool SkipAfterAccountSuccess { get; set; }
    public long StartRow { get; set; }
    public bool DebugMode { get; set; }
    public int? MaxUnacknowledged { get; set; }

    [JsonIgnore]
    public static readonly string[] ProxyKinds = ["socks5", "http"];

    /// <summary>把可映射的部分转成任务选项；其余由离线实现自行忽略。</summary>
    public SimulationOptions ToSimulationOptions() => new(
        Concurrency: Math.Clamp(Concurrency, 1, 8192),
        TimeoutSeconds: Math.Clamp(TimeoutSeconds, 1, 60),
        Retries: Math.Clamp(RetryCount, 0, 5),
        Speed: 0,
        AutoPrefetch: true,
        HeaderUses: Math.Clamp(PublicHeaderReuse, 1, 1_000_000),
        DeviceUses: Math.Clamp(DeviceMaxUses, 1, 2_147_483_647))
    {
        MaxUnacknowledged = MaxUnacknowledged is int window && SimulationOptions.IsValidWindow(window) ? window : null
    };

    /// <summary>与宿主同一套边界校验；越界直接拒绝保存。</summary>
    public void Validate()
    {
        if (SourceUrl.Length > 2048) throw new InvalidOperationException("代理 API 过长。");
        if (!ProxyKinds.Contains(ProxyKind, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("代理协议无效。");
        if (Concurrency is < 1 or > 8192) throw new InvalidOperationException("并发数超出范围。");
        if (RetryCount is < 0 or > 5) throw new InvalidOperationException("重试次数超出范围。");
        if (TimeoutSeconds is < 1 or > 60) throw new InvalidOperationException("超时秒数超出范围。");
        if (PublicHeaderReuse is < 1 or > 1_000_000) throw new InvalidOperationException("公共头次数超出范围。");
        if (DeviceMaxUses < 1) throw new InvalidOperationException("设备次数超出范围。");
        if (DeviceCooldownSeconds is < 0 or > 3600) throw new InvalidOperationException("设备冷却超出范围。");
        if (StartRow < 0) throw new InvalidOperationException("起始行不能为负。");
        if (!SimulationOptions.IsValidWindow(MaxUnacknowledged)) throw new InvalidOperationException("前冲窗口超出范围。");
    }
}

/// <summary>设置的本地持久化。写入走临时文件替换，避免半截文件。</summary>
public sealed class ProviderSettingsStore
{
    private static readonly JsonSerializerOptions Format = new() { WriteIndented = true };
    private readonly string path;

    public ProviderSettingsStore(string dataRoot)
    {
        Directory.CreateDirectory(dataRoot);
        path = Path.Combine(dataRoot, "provider-settings.json");
    }

    public string FilePath => path;

    public ProviderSettings Load()
    {
        try
        {
            if (!File.Exists(path)) return new ProviderSettings();
            return JsonSerializer.Deserialize<ProviderSettings>(File.ReadAllText(path), Format) ?? new ProviderSettings();
        }
        catch (JsonException) { return new ProviderSettings(); }
        catch (IOException) { return new ProviderSettings(); }
    }

    public void Save(ProviderSettings settings)
    {
        settings.Validate();
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(settings, Format));
        File.Move(temporary, path, overwrite: true);
    }
}
