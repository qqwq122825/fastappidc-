namespace Node.Engine;

/// <summary>Format parsing only, never authenticates an account or password.</summary>
public static class AccountPasswordFormat
{
    public static bool TrySplit(ReadOnlySpan<byte> line,out int separator,out int delimiterLength)
    {
        separator=line.IndexOf("---"u8);delimiterLength=0;
        if(separator<=0)return false;
        delimiterLength=line[separator..].StartsWith("----"u8)?4:3;
        return HasValue(line[..separator])&&HasValue(line[(separator+delimiterLength)..]);
    }
    private static bool HasValue(ReadOnlySpan<byte> value)
    {
        foreach(var b in value)if(b is not (9 or 10 or 13 or 32))return true;
        return false;
    }
}
