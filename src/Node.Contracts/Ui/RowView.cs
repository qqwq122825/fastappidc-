namespace Node.Contracts.Ui;

/// <summary>Business fields shared by the task result table and its HTTP representation.</summary>
// Project missing input labels (for example a blank line) as empty strings, never as raw input.
public sealed record RowView(int Number, string Account, string Password, string Outcome, long ElapsedMs,
    int TimeoutCount, int EntrySwitchCount, int AttemptCount, DeviceUsage DeviceUsage, string Reason)
{
    // Exact comparisons only; no trimming, interpolation, prefix matching or raw diagnostic fallback.
    public string Outcome { get; } = DisplayLabel.IsResult(Outcome) ? Outcome : "其他";
    public string Reason { get; } = DisplayLabel.IsReason(Reason) ? Reason : "其他";
}

internal static class DisplayLabel
{
    internal static bool IsResult(string? value) => value is
        "密码正确" or "密码错误" or "未激活" or "锁定" or "双重验证" or "不存在" or "超时" or "其他" or
        "解析成功未验证" or "空行" or "编码非法" or "超长行" or "已成功跳过" or
        "未验证" or "未回传" or "用户停止";

    internal static bool IsReason(string? value) => IsResult(value) || value is
        "解析成功" or "UTF-8 编码非法" or "行长度超过限制" or "用户停止（未回传）" or
        "模拟匹配" or "模拟不匹配" or "模拟未激活" or "模拟锁定" or "模拟需要双重验证" or
        "模拟记录不存在" or "模拟超时" or "模拟未知结果" or "模拟 503 服务不可用" or "模拟入口故障（无响应）";
}

public readonly record struct DeviceUsage(int Used, int Max);
