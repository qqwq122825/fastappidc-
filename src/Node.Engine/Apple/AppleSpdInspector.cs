using System.Security.Cryptography;
using System.Text;
using Node.Engine.Verification;

namespace Node.Engine.Apple;

/// <summary>Safe facts extracted from an M2-authenticated Apple SPD payload.
/// Decrypted plist bytes and SRP secrets are never returned, logged or persisted.</summary>
public sealed record AppleSpdClassification(
    bool Decrypted,
    bool Resolved,
    long? Ut,
    long? AuthMode,
    bool HasTwoFactorPhone,
    string AccountTwoFactorStatus,
    AccountOutcome? Outcome,
    string Rule,
    string Code,
    string Reason);

/// <summary>Implements fastappid3's current spd-ut-phone-v2-experimental rules.</summary>
public static class AppleSpdInspector
{
    public const string RuleVersion = "spd-ut-phone-v2-experimental";
    private const int MaximumSpdBytes = 2 * 1024 * 1024;
    private static readonly HashSet<string> TwoFactorAu = new(StringComparer.OrdinalIgnoreCase)
        { "repair", "secondaryAuth", "trustedDeviceSecondaryAuth", "hsa", "hsa2" };

    public static AppleSpdClassification Inspect(byte[]? spd, ReadOnlySpan<byte> sessionKey,
        ReadOnlySpan<byte> sharedSecret, string? au)
    {
        if (spd is null || spd.Length == 0)
            return Unresolved("SPD_MISSING", "SPD字段缺失；保留GSA分类。");
        if (spd.Length > MaximumSpdBytes || spd.Length % 16 != 0)
            return Unresolved("SPD_INVALID", "SPD长度不合法；保留GSA分类。");

        var materials = new List<byte[]>(3);
        AddDistinct(materials, sessionKey.ToArray());
        AddDistinct(materials, sharedSecret.ToArray());
        if (sharedSecret.Length is > 0 and <= AppleSrpClient.PublicKeyBytes)
        {
            var padded = new byte[AppleSrpClient.PublicKeyBytes];
            sharedSecret.CopyTo(padded.AsSpan(padded.Length - sharedSecret.Length));
            AddDistinct(materials, padded);
        }

        foreach (var material in materials)
        {
            try
            {
                var root = Decrypt(spd, material) as PlDict;
                if (root is null) continue;
                var ut = root.Int("ut");
                var authMode = root.Int("authmode");
                var has2Fa = root.Dict("additionalInfo")?.Arr("phoneNumbers")?.Items
                    .OfType<PlDict>().Any(phone => string.Equals(phone.Str("type"), "2fa", StringComparison.OrdinalIgnoreCase)) == true;
                if (authMode == 1 && ut is 1 or 2)
                    return new(true, true, ut, authMode, has2Fa, "unknown", AccountOutcome.PasswordCorrect,
                        RuleVersion, "SPD_UT" + ut, $"SPD已验证解密：ut={ut}; authmode=1；密码正确（实验规则）。");
                var auth=(au ?? "").Trim();
                if (authMode == 1 && ut == 4 && has2Fa)
                {
                    if (auth.Length == 0)
                        return new(true, true, ut, authMode, true, "enabled", null,
                            RuleVersion, "SPD_UT4_2FA_ENABLED", "SPD已验证解密：ut=4; authmode=1; phone.type=2fa；双重验证已启用，当前无挑战（实验规则）。");
                    if (TwoFactorAu.Contains(auth))
                        return new(true, true, ut, authMode, true, "enabled", AccountOutcome.TwoFactor,
                            RuleVersion, "SPD_UT4_2FA", "SPD已验证解密：ut=4; authmode=1; phone.type=2fa；需要二次验证（实验规则）。");
                }
                return new(true, false, ut, authMode, has2Fa, has2Fa&&authMode==1&&ut==4?"enabled":"unknown", null, RuleVersion, "SPD_UNRESOLVED",
                    $"SPD已验证解密但规则未命中（ut={Text(ut)}; authmode={Text(authMode)}; phone.2fa={(has2Fa ? 1 : 0)}）；保留GSA分类。");
            }
            catch (Exception error) when (error is CryptographicException or InvalidDataException or ArgumentException)
            {
                // Try the next key derivation used by deployed SPD variants.
            }
        }
        return Unresolved("SPD_DECRYPT", "SPD无法用已验证会话材料解密；保留GSA分类。");
    }

    private static PlValue Decrypt(byte[] ciphertext, byte[] material)
    {
        if (material.Length == 0) throw new CryptographicException("empty SPD material");
        using var keyHmac = new HMACSHA256(material);
        using var ivHmac = new HMACSHA256(material);
        var key = keyHmac.ComputeHash(Encoding.ASCII.GetBytes("extra data key:"));
        var iv = ivHmac.ComputeHash(Encoding.ASCII.GetBytes("extra data iv:"))[..16];
        using var aes = Aes.Create();
        aes.KeySize = 256; aes.BlockSize = 128; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
        aes.Key = key; aes.IV = iv;
        using var decryptor = aes.CreateDecryptor();
        var clear = decryptor.TransformFinalBlock(ciphertext, 0, ciphertext.Length);
        if (clear.Length == 0 || clear.Length > MaximumSpdBytes) throw new InvalidDataException("SPD plaintext size invalid");
        return Plist.Parse(clear);
    }

    private static void AddDistinct(List<byte[]> list, byte[] value)
    {
        if (value.Length > 0 && !list.Any(existing => existing.AsSpan().SequenceEqual(value))) list.Add(value);
    }

    private static string Text(long? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?";
    private static AppleSpdClassification Unresolved(string code, string reason)
        => new(false, false, null, null, false, "unknown", null, RuleVersion, code, reason);
}
