param([string]$Directory = (Join-Path $PSScriptRoot '..\artifacts\tls-fixture'))
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Path $Directory -Force | Out-Null
$rsa = [System.Security.Cryptography.RSA]::Create(2048)
try {
    $request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=localhost', $rsa, [System.Security.Cryptography.HashAlgorithmName]::SHA256, [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $san = [System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $san.AddDnsName('localhost')
    $san.AddIpAddress([System.Net.IPAddress]::Loopback)
    $request.CertificateExtensions.Add($san.Build())
    $request.CertificateExtensions.Add([System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($false,$false,0,$true))
    $oids = [System.Security.Cryptography.OidCollection]::new()
    [void]$oids.Add([System.Security.Cryptography.Oid]::new('1.3.6.1.5.5.7.3.1'))
    $request.CertificateExtensions.Add([System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension]::new($oids,$true))
    $cert = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-5), [DateTimeOffset]::UtcNow.AddDays(2))
    try {
        # Public fixture password only. This certificate is NOT installed into a trust store.
        [IO.File]::WriteAllBytes((Join-Path $Directory 'localhost.pfx'), $cert.Export([System.Security.Cryptography.X509Certificates.X509ContentType]::Pfx, 'fixture-only-not-production'))
        [IO.File]::WriteAllText((Join-Path $Directory 'localhost.pem'), [System.Security.Cryptography.PemEncoding]::WriteString('CERTIFICATE', $cert.RawData))
        Write-Output 'Created localhost TLS fixture; no OS trust/firewall changes.'
    } finally { $cert.Dispose() }
} finally { $rsa.Dispose() }
