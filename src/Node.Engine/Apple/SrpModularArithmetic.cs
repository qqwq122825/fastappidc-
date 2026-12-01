using System.Numerics;
using Sdcb.Arithmetic.Gmp;

namespace Node.Engine.Apple;

/// <summary>
/// Uses the optimized Windows x64 GMP runtime for SRP modular exponentiation.
/// Unsupported platforms, a missing native payload, or a native initialization
/// failure transparently fall back to System.Numerics.BigInteger.
/// </summary>
public static class SrpModularArithmetic
{
    private const string NativeBackend = "GMP 6.3 (Windows x64)";
    private const string ManagedBackend = ".NET BigInteger";
    private static readonly object Sync = new();
    // 0 = not probed, 1 = GMP active, -1 = managed fallback.
    private static int nativeState;
    private static string fallbackReason = "";

    public static bool NativeAvailable
    {
        get { EnsureInitialized(); return Volatile.Read(ref nativeState) == 1; }
    }

    public static string BackendName => NativeAvailable ? NativeBackend : ManagedBackend;
    public static string FallbackReason { get { EnsureInitialized(); return fallbackReason; } }

    public static BigInteger ModPow(BigInteger value, BigInteger exponent, BigInteger modulus)
    {
        if (exponent.Sign < 0 || modulus.Sign <= 0)
            return BigInteger.ModPow(value, exponent, modulus);
        if (!NativeAvailable)
            return BigInteger.ModPow(value, exponent, modulus);
        try
        {
            using var gValue = ToGmp(value);
            using var gExponent = ToGmp(exponent);
            using var gModulus = ToGmp(modulus);
            using var result = exponent.Sign > 0 && !modulus.IsEven
                ? GmpInteger.PowerModSecure(gValue, gExponent, gModulus)
                : GmpInteger.PowerMod(gValue, gExponent, gModulus);
            return FromGmp(result);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            DisableNative(ex);
            return BigInteger.ModPow(value, exponent, modulus);
        }
    }

    private static void EnsureInitialized()
    {
        if (Volatile.Read(ref nativeState) != 0) return;
        lock (Sync)
        {
            if (nativeState != 0) return;
            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            {
                fallbackReason = "GMP runtime is packaged for Windows x64 only.";
                Volatile.Write(ref nativeState, -1);
                return;
            }
            if (string.Equals(Environment.GetEnvironmentVariable("NODE_SRP_DISABLE_GMP"), "1", StringComparison.Ordinal))
            {
                fallbackReason = "Disabled by NODE_SRP_DISABLE_GMP=1.";
                Volatile.Write(ref nativeState, -1);
                return;
            }
            try
            {
                using var two = GmpInteger.From(2);
                using var three = GmpInteger.From(3);
                using var five = GmpInteger.From(5);
                using var probe = GmpInteger.PowerModSecure(two, three, five);
                if (probe.ToUInt32() != 3) throw new InvalidOperationException("GMP startup self-test failed.");
                Volatile.Write(ref nativeState, 1);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                DisableNative(ex);
            }
        }
    }

    private static GmpInteger ToGmp(BigInteger value)
    {
        if (value.Sign < 0) return GmpInteger.Parse(value.ToString(System.Globalization.CultureInfo.InvariantCulture), 10);
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        return GmpInteger.Parse(bytes.Length == 0 ? "0" : Convert.ToHexString(bytes), 16);
    }

    private static BigInteger FromGmp(GmpInteger value)
    {
        var hex = value.ToString(16);
        if (hex.StartsWith("-", StringComparison.Ordinal))
            return BigInteger.Parse(value.ToString(10), System.Globalization.CultureInfo.InvariantCulture);
        if ((hex.Length & 1) != 0) hex = "0" + hex;
        return new BigInteger(Convert.FromHexString(hex), isUnsigned: true, isBigEndian: true);
    }

    private static void DisableNative(Exception ex)
    {
        fallbackReason = ex.GetType().Name;
        Volatile.Write(ref nativeState, -1);
    }
}
