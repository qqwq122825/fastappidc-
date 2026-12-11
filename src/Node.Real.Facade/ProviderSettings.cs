using System.Text.Json;
using Node.Contracts;

namespace Node.Real.Facade;

/// <summary>任务与代理设置，字段与主界面一致。离线实现只保存与校验。</summary>
public sealed class ProviderSettings
{
    public string SourceUrl { get; set; } = "";
    public string ProxyKind { get; set; } = "socks5";
    public int Concurrency { get; set; } = 3000;
    public bool LowIpMode { get; set; } = true;
    /// <summary>低IP模式的IP池目标；0 表示默认 200，多IP模式下忽略。</summary>
    public int LowIpPoolTarget { get; set; } = FileSimulationRequest.DefaultLowIpPoolTarget;
    public int RetryCount { get; set; } = 3;
    public int TimeoutSeconds { get; set; } = 15;
    public bool PublicHeadersThroughProxy { get; set; } = true;
    /// <summary>公共头（anisette v3）服务地址，逗号分隔；空 = 内置公共列表。改完重启生效。</summary>
    public string AnisetteOrigins { get; set; } = "";
    public int PublicHeaderReuse { get; set; } = 5;
    public int DeviceMaxUses { get; set; } = 29;
    public int DeviceCooldownSeconds { get; set; }
    public bool SkipAfterAccountSuccess { get; set; } = true;
    public long StartRow { get; set; }
    public bool DebugMode { get; set; }
    public int? MaxUnacknowledged { get; set; }
    /// <summary>预读窗口行数上限；0 恢复按可用内存自适应的旧策略。</summary>
    public int MaxBufferedRows { get; set; } = FileSimulationRequest.DefaultMaxBufferedRows;
    /// <summary>网页服务端口（--web 模式）。</summary>
    public int ListenPort { get; set; } = 8776;
    /// <summary>网页访问密码；空表示无需密码（仅回环）。</summary>
    public string AccessPassword { get; set; } = "";
    /// <summary>允许外部 HTTP 访问（监听 0.0.0.0）；关闭则仅监听 127.0.0.1。</summary>
    public bool ExternalHttp { get; set; }

    public void Validate()
    {
        if (SourceUrl.Length > 2048) throw new InvalidOperationException("代理 API 过长。");
        if (Concurrency is < 1 or > 8192) throw new InvalidOperationException("并发数超出范围。");
        if (RetryCount is < 0 or > 5) throw new InvalidOperationException("重试次数超出范围。");
        if (TimeoutSeconds is < 1 or > 60) throw new InvalidOperationException("超时秒数超出范围。");
        if (PublicHeaderReuse is < 1 or > 1_000_000) throw new InvalidOperationException("公共头次数超出范围。");
        if (DeviceMaxUses < 1) throw new InvalidOperationException("设备次数超出范围。");
        if (DeviceCooldownSeconds is < 0 or > 3600) throw new InvalidOperationException("设备冷却超出范围。");
        if (StartRow < 0) throw new InvalidOperationException("起始行不能为负。");
        if (MaxBufferedRows != 0 && MaxBufferedRows is < 100000 or > 100000000) throw new InvalidOperationException("预读窗口超出范围。");
        if (LowIpPoolTarget is < 0 or > 8192) throw new InvalidOperationException("低IP模式IP池目标超出范围（0..8192）。");
        if (AnisetteOrigins.Length > 2048) throw new InvalidOperationException("公共头服务地址过长。");
        foreach (var origin in AnisetteOrigins.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new InvalidOperationException("公共头服务地址必须是 http(s) URL：" + origin);
    }
}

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
        try { return File.Exists(path) ? JsonSerializer.Deserialize<ProviderSettings>(File.ReadAllText(path), Format) ?? new() : new(); }
        catch (JsonException) { return new(); }
        catch (IOException) { return new(); }
    }

    public void Save(ProviderSettings settings)
    {
        settings.Validate();
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings, Format));
        File.Move(temp, path, overwrite: true);
    }
}
