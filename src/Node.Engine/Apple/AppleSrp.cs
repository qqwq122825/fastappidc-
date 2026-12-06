using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;

namespace Node.Engine.Apple;

/// <summary>Apple's GSA/IDMSA SRP-6a variant.
///
/// It is NOT textbook SRP-6a: x is derived from PBKDF2 over SHA-256(password) and the
/// client may send the digest (s2k) or its hex string (s2k_fo). GSA hashes the minimal
/// big-endian A/B, the web (IDMSA) client uses the 256-byte padded A.
/// Only the protocol math lives here; no network, no credential logging.</summary>
public sealed class AppleSrpClient
{
    public const string ProtocolS2k = "s2k";
    public const string ProtocolS2kFo = "s2k_fo";
    public const int PublicKeyBytes = 256;

    private const string N_HEX =
        "AC6BDB41324A9A9BF166DE5E1389582FAF72B6651987EE07FC3192943DB56050A37329CBB4" +
        "A099ED8193E0757767A13DD52312AB4B03310DCD7F48A9DA04FD50E8083969EDB767B0CF" +
        "6095179A163AB3661A05FBD5FAAAE82918A9962F0B93B855F97993EC975EEAA80D740ADB" +
        "F4FF747359D041D5C33EA71D281E446B14773BCA97B43A23FB801676BD207A436C6481F1" +
        "D2B9078717461A5B9D32E688F87748544523B524B0D57D5EA77A2775D2ECFA032CFBDBF5" +
        "2FB3786160279004E57AE6AF874E7303CE53299CCC041C7BC308D82A5698F3A8D0C38271" +
        "AE35F8E9DBFBB694B5C803D89F7AE435DE236D525F54759B65E372FCD68EF20FA7111F9E" +
        "4AFF73";

    private static readonly BigInteger N = ParseUnsigned(Convert.FromHexString(N_HEX));
    private static readonly BigInteger G = 2;
    private static readonly byte[] NMask = Hash(ToMinimal(N));
    private static readonly byte[] GMask = Hash(Pad(G));
    // k = H(N_min || G_padded): one hash over the concatenation, not two hashes joined.
    private static readonly BigInteger K = ParseUnsigned(Hash(Concat(ToMinimal(N), Pad(G))));
    private static readonly byte[] IdentityMix = Xor(NMask, GMask);

    private readonly string password;
    private readonly BigInteger ephemeral;
    private readonly byte[] publicKeyBytes;
    private long computeTicks;

    /// <param name="paddedPublicKey">true for the IDMSA web flow (256-byte A), false for GSA (minimal A).</param>
    /// <param name="ephemeral">Deterministic private ephemeral, for offline tests only.</param>
    public AppleSrpClient(string account, string password, bool paddedPublicKey, byte[]? ephemeral = null)
    {
        if (account.Length is 0 or > 4096 || password.Length is 0 or > 4096)
            throw new ArgumentException("Apple credential exceeds limit.", nameof(account));
        AccountBytes = Encoding.UTF8.GetBytes(account);
        this.password = password;
        this.ephemeral = ephemeral is null ? RandomSecret() : ParseUnsigned(ephemeral);
        if (this.ephemeral.Sign <= 0) throw new ArgumentException("Invalid SRP ephemeral.", nameof(ephemeral));
        var started=Stopwatch.GetTimestamp();var publicKey = SrpModularArithmetic.ModPow(G, this.ephemeral, N);computeTicks+=Stopwatch.GetTimestamp()-started;
        publicKeyBytes = paddedPublicKey ? Pad(publicKey) : ToMinimal(publicKey);
    }

    public byte[] AccountBytes { get; }

    /// <summary>A exactly as sent on the wire (minimal for GSA, 256-byte for IDMSA).</summary>
    public byte[] PublicKey => publicKeyBytes;

    public byte[] M1 { get; private set; } = [];
    public byte[] ExpectedServerProof { get; private set; } = [];
    /// <summary>SHA-256(S_minimal), retained only for decrypting Apple's verified SPD payload.</summary>
    public byte[] SessionKey { get; private set; } = [];
    /// <summary>Minimal unsigned SRP shared secret. Never log or persist this value.</summary>
    public byte[] SharedSecret { get; private set; } = [];
    public int ComputeMicroseconds => (int)Math.Clamp(Math.Round(computeTicks*1_000_000d/Stopwatch.Frequency),0,int.MaxValue);

    /// <summary>Consumes the server challenge and returns M1 (the proof sent back).</summary>
    public byte[] ComputeProof(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> serverPublic, int iterations, string protocol)
    {
        if (salt.Length is < 1 or > 1024) throw new InvalidDataException("Invalid GSA salt.");
        if (serverPublic.Length is < 1 or > PublicKeyBytes + 1) throw new InvalidDataException("Invalid GSA public key.");
        if (iterations is < 1 or > 1_000_000) throw new InvalidDataException("Invalid GSA iteration count.");
        if (protocol is not (ProtocolS2k or ProtocolS2kFo)) throw new InvalidDataException("Unsupported GSA password protocol.");
        var started=Stopwatch.GetTimestamp();
        try
        {
            var serverBytes = serverPublic.ToArray();
            var b = ParseUnsigned(serverBytes);
            if (BigInteger.Remainder(b, N).IsZero) throw new InvalidDataException("Invalid server B (B % N == 0).");
            var u = ParseUnsigned(Hash(Concat(publicKeyBytes, serverBytes)));
            if (u.IsZero) throw new InvalidDataException("Invalid server u == 0.");
            var passwordKey = DerivePassword(password, salt, iterations, protocol);
            var inner = Hash(Concat(":"u8.ToArray(), passwordKey));
            var x = ParseUnsigned(Hash(Concat(salt.ToArray(), inner)));
            var baseValue = BigInteger.Remainder(b - K * SrpModularArithmetic.ModPow(G, x, N), N);
            if (baseValue.Sign < 0) baseValue += N;
            var s = SrpModularArithmetic.ModPow(baseValue, ephemeral + u * x, N);
            SharedSecret = ToMinimal(s);
            SessionKey = Hash(SharedSecret);
            M1 = Hash(Concat(IdentityMix, Hash(AccountBytes), salt.ToArray(), publicKeyBytes, serverBytes, SessionKey));
            ExpectedServerProof = Hash(Concat(publicKeyBytes, M1, SessionKey));
            return M1;
        }
        finally{computeTicks+=Stopwatch.GetTimestamp()-started;}
    }

    public bool VerifyServerProof(ReadOnlySpan<byte> serverProof)
        => serverProof.Length == 32 && ExpectedServerProof.Length == 32 && CryptographicOperations.FixedTimeEquals(serverProof, ExpectedServerProof);

    public static byte[] DerivePassword(string password, ReadOnlySpan<byte> salt, int iterations, string protocol)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        var secret = protocol == ProtocolS2kFo ? Encoding.ASCII.GetBytes(Convert.ToHexString(digest).ToLowerInvariant()) : digest;
        return Rfc2898DeriveBytes.Pbkdf2(secret, salt.ToArray(), iterations, HashAlgorithmName.SHA256, 32);
    }

    public static BigInteger ParseUnsigned(ReadOnlySpan<byte> value) => new(value, isUnsigned: true, isBigEndian: true);

    public static byte[] ToMinimal(BigInteger value) => value.Sign == 0 ? [0] : value.ToByteArray(isUnsigned: true, isBigEndian: true);

    public static byte[] Pad(BigInteger value)
    {
        var minimal = ToMinimal(value);
        if (minimal.Length >= PublicKeyBytes) return minimal;
        var padded = new byte[PublicKeyBytes];
        minimal.CopyTo(padded, PublicKeyBytes - minimal.Length);
        return padded;
    }

    public static byte[] Hash(byte[] data) => SHA256.HashData(data);

    // ---- Server side of the same exchange. Used by offline protocol tests and by any
    // future compatibility harness; identical math, opposite inputs. ----

    public static BigInteger GroupPrime => N;
    public static BigInteger GroupGenerator => G;
    public static BigInteger Multiplier => K;

    public static BigInteger PasswordScalar(string password, ReadOnlySpan<byte> salt, int iterations, string protocol)
        => ParseUnsigned(Hash(Concat(salt.ToArray(), Hash(Concat(":"u8.ToArray(), DerivePassword(password, salt, iterations, protocol))))));

    public static BigInteger Verifier(string password, ReadOnlySpan<byte> salt, int iterations, string protocol)
        => SrpModularArithmetic.ModPow(G, PasswordScalar(password, salt, iterations, protocol), N);

    public static byte[] ServerPublicKey(BigInteger verifier, BigInteger serverSecret)
    {
        var value = BigInteger.Remainder(K * verifier + SrpModularArithmetic.ModPow(G, serverSecret, N), N);
        return ToMinimal(value.Sign < 0 ? value + N : value);
    }

    public static (byte[] M1, byte[] M2) ServerProofs(byte[] account, byte[] salt, byte[] clientPublic, byte[] serverPublic, BigInteger verifier, BigInteger serverSecret)
    {
        var u = ParseUnsigned(Hash(Concat(clientPublic, serverPublic)));
        var mixed = BigInteger.Remainder(ParseUnsigned(clientPublic) * SrpModularArithmetic.ModPow(verifier, u, N), N);
        var shared = SrpModularArithmetic.ModPow(mixed, serverSecret, N);
        var key = Hash(ToMinimal(shared));
        var m1 = Hash(Concat(IdentityMix, Hash(account), salt, clientPublic, serverPublic, key));
        var m2 = Hash(Concat(clientPublic, m1, key));
        return (m1, m2);
    }


    public static byte[] Concat(params byte[][] chunks)
    {
        var total = 0;
        foreach (var chunk in chunks) total += chunk.Length;
        var output = new byte[total];
        var offset = 0;
        foreach (var chunk in chunks) { chunk.CopyTo(output, offset); offset += chunk.Length; }
        return output;
    }

    private static byte[] Xor(byte[] left, byte[] right)
    {
        var output = new byte[Math.Min(left.Length, right.Length)];
        for (var i = 0; i < output.Length; i++) output[i] = (byte)(left[i] ^ right[i]);
        return output;
    }

    private static BigInteger RandomSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var value = ParseUnsigned(bytes);
        return value.Sign == 0 ? BigOne : value;
    }

    private static readonly BigInteger BigOne = new(1);
}
