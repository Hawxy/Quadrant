using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Quadrant.Transport.Security;

/// <summary>
/// A self-signed ECDSA P-256 certificate that identifies a host or client in TLS. Peers pin each other by the
/// SHA-256 fingerprint of the certificate after PIN pairing, so no certificate authority is involved.
/// </summary>
public sealed class Identity : IDisposable
{
    private Identity(X509Certificate2 certificate)
    {
        Certificate = certificate;
        Fingerprint = FingerprintOf(certificate);
    }

    public X509Certificate2 Certificate { get; }

    /// <summary>Upper-case hex SHA-256 of the DER certificate.</summary>
    public string Fingerprint { get; }

    public static string FingerprintOf(X509Certificate certificate) => Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    /// <summary>Formats a fingerprint in groups of four for people to compare.</summary>
    public static string Display(string fingerprint)
    {
        var groups = new string[(fingerprint.Length + 3) / 4];
        for (var i = 0; i < groups.Length; i++)
            groups[i] = fingerprint.Substring(i * 4, Math.Min(4, fingerprint.Length - (i * 4)));

        return string.Join(' ', groups);
    }

    /// <summary>Loads the identity stored at <paramref name="path"/> (PKCS#12), creating it on first use.</summary>
    public static Identity LoadOrCreate(string path, string commonName)
    {
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllBytes(path, Create(commonName));
        }

        // Schannel needs the key in a key container, not an ephemeral key, so load it from PKCS#12.
        return new Identity(X509CertificateLoader.LoadPkcs12FromFile(path, null));
    }

    /// <summary>An identity that is never stored, for tests.</summary>
    public static Identity CreateEphemeral(string commonName) => new(X509CertificateLoader.LoadPkcs12(Create(commonName), null));

    private static byte[] Create(string commonName)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(new X500DistinguishedName($"CN={commonName}"), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], critical: false));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(30));
        return certificate.Export(X509ContentType.Pkcs12);
    }

    public void Dispose() => Certificate.Dispose();
}
