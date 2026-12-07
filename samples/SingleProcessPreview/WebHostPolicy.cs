using System.Globalization;
using System.Net;

namespace SingleProcessPreview;

internal static class WebHostPolicy
{
    // A NAT can preserve its public address in Host. A decimal IPv4 literal cannot
    // change its DNS resolution. Never consult forwarded headers, DNS or public-IP services.
    internal static bool AllowsPublicAlias(string? authority, int listenPort, bool externalWithCustomPassword)
    {
        if (!externalWithCustomPassword || string.IsNullOrEmpty(authority) || authority.Length > 21 ||
            listenPort is < 1 or > 65535) return false;
        int split = authority.IndexOf(':');
        string literal;
        if (split < 0)
        {
            if (listenPort != 80) return false;
            literal = authority;
        }
        else
        {
            if (authority[(split + 1)..] != listenPort.ToString(CultureInfo.InvariantCulture)) return false;
            literal = authority[..split];
        }
        if (!IPAddress.TryParse(literal, out var ip) || !PreviewServer.IsShareableV4(ip) ||
            PreviewServer.IsPrivateV4(ip) || literal != ip.ToString()) return false;
        var a = ip.GetAddressBytes();
        return !(a[0] == 100 && a[1] is >= 64 and <= 127) &&
            !(a[0] == 192 && a[1] == 0 && a[2] is 0 or 2) &&
            !(a[0] == 192 && a[1] == 88 && a[2] == 99) &&
            !(a[0] == 198 && (a[1] is 18 or 19 || (a[1] == 51 && a[2] == 100))) &&
            !(a[0] == 203 && a[1] == 0 && a[2] == 113);
    }
}

internal static class WebHostPolicyTests
{
    internal static bool Check()
    {
        if (!WebHostPolicy.AllowsPublicAlias("8.8.8.8:8776", 8776, true) ||
            !WebHostPolicy.AllowsPublicAlias("8.8.8.8", 80, true) ||
            WebHostPolicy.AllowsPublicAlias("8.8.8.8:8776", 8776, false)) return false;
        foreach (var invalid in new string?[] { null, "", "8.8.8.8", "8.8.8.8:8777", "8.8.8.8:08776",
            "127.0.0.1:8776", "192.168.1.2:8776", "169.254.1.2:8776", "8.8.8.8.:8776", "8.8.8.8:8776#",
            "dns.example:8776", "dns.example@8.8.8.8:8776", "[::1]:8776", "134744072:8776",
            "010.010.010.010:8776", "224.0.0.1:8776", "198.51.100.9:8776", "100.64.1.1:8776" })
            if (WebHostPolicy.AllowsPublicAlias(invalid, 8776, true)) return false;
        return true;
    }
}
