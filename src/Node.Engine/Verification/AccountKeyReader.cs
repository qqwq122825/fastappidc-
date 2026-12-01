using System.Security.Cryptography;
using System.Text;

namespace Node.Engine.Verification;

/// <summary>Owned by one streaming producer. Reuse native SHA state instead of creating
/// a CNG hash per row; a fixed small account cache accelerates adjacent duplicates.</summary>
public sealed class AccountKeyReader : IDisposable
{
    private readonly IncrementalHash hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly byte[] last=new byte[256];private int lastLength;private AccountKey lastKey;
    private static readonly UTF8Encoding Utf8=new(false,true);
    public AccountKey? Read(ReadOnlySpan<byte> line,bool firstLine)
    {
        if(firstLine&&line.StartsWith("\uFEFF"u8))line=line[3..];if(!AccountPasswordFormat.TrySplit(line,out var separator,out _))return null;var account=line[..separator];
        if(lastLength>0&&account.SequenceEqual(last.AsSpan(0,lastLength)))return lastKey;
        try{Utf8.GetCharCount(account);}catch(DecoderFallbackException){return null;}
        Span<byte> digest=stackalloc byte[32];hash.AppendData(account);if(!hash.TryGetHashAndReset(digest,out var length)||length!=32)throw new CryptographicException("Account hash failed.");var key=AccountKey.From(digest);
        if(account.Length<=last.Length){account.CopyTo(last);lastLength=account.Length;lastKey=key;}return key;
    }
    public void Dispose(){hash.Dispose();Array.Clear(last);}
}
