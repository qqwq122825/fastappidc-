namespace Node.Contracts.Ui;

/// <summary>Business fields shared by the task result table and its HTTP representation.</summary>
public sealed record RowView(int Number, string Account, string Password, string Outcome, long ElapsedMs,
    int TimeoutCount, int EntrySwitchCount, int AttemptCount, DeviceUsage DeviceUsage, string Reason)
{
    // Only fixed display labels cross this boundary, including when a caller deserializes a row.
    // Get-only prevents record copies from overwriting these properties with raw diagnostics.
    public string Outcome { get; } = Outcome switch
    {
        "密码正确" or "密码错误" or "未激活" or "锁定" or "双重验证" or "不存在" or "超时" => Outcome,
        "未验证" or "未回传" or "用户停止" => "未验证",
        _ => "其他"
    };

    public string Reason { get; } = Outcome switch
    {
        "密码正确" => "模拟匹配",
        "密码错误" => "模拟不匹配",
        "未激活" => "模拟未激活",
        "锁定" => "模拟锁定",
        "双重验证" => "模拟需要双重验证",
        "不存在" => "模拟记录不存在",
        "超时" => "模拟超时",
        "未验证" or "未回传" or "用户停止" => "用户停止（未回传）",
        "其他" when Reason == "模拟 503 服务不可用" => "模拟 503 服务不可用",
        "其他" when Reason == "模拟入口故障（无响应）" => "模拟入口故障（无响应）",
        _ => "模拟未知结果"
    };
}

public readonly record struct DeviceUsage(int Used, int Max);
