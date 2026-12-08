namespace OfflineDesktop;

// A UI spelling of the offline fixture key. An accepted mailbox never leaves this process.
internal static class OfflineFixtureInput
{
    internal static bool TryAccount(string? input, out string account)
    {
        account = string.Empty;
        if (input is null) return false;
        var value = input.AsSpan().Trim();
        const string suffix = "@example.test";
        if (value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            value = value[..^suffix.Length];
        if (value.Length is < 5 or > 12 || !value.StartsWith("demo", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (char c in value[4..])
            if (c is < '0' or > '9') return false;
        account = string.Concat("demo".AsSpan(), value[4..]);
        return true;
    }
}
