using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Quadrant.Transport.Security;

/// <summary>The side of a TLS handshake an identity plays.</summary>
public enum IdentityRole
{
    /// <summary>Its key goes in the TPM when there is one.</summary>
    Client,

    /// <summary>Its key stays in software, since Schannel cannot use a TPM key for the server's side of a handshake.</summary>
    Server,
}

/// <summary>
/// A self-signed ECDSA P-256 certificate that identifies a host or client in TLS. Peers pin each other by the
/// SHA-256 fingerprint of the certificate after PIN pairing, so no certificate authority is involved.
/// </summary>
public sealed class Identity : IDisposable
{
    private const string TpmProvider = "Microsoft Platform Crypto Provider";

    private Identity(X509Certificate2 certificate, string keyProvider)
    {
        Certificate = certificate;
        Fingerprint = FingerprintOf(certificate);
        KeyProvider = keyProvider;
    }

    public X509Certificate2 Certificate { get; }

    /// <summary>Upper-case hex SHA-256 of the DER certificate.</summary>
    public string Fingerprint { get; }

    /// <summary>The CNG provider holding the private key.</summary>
    public string KeyProvider { get; }

    public static string FingerprintOf(X509Certificate certificate) => Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    /// <summary>Formats a fingerprint in groups of four for people to compare.</summary>
    public static string Display(string fingerprint)
    {
        var groups = new string[(fingerprint.Length + 3) / 4];
        for (var i = 0; i < groups.Length; i++)
            groups[i] = fingerprint.Substring(i * 4, Math.Min(4, fingerprint.Length - (i * 4)));

        return string.Join(' ', groups);
    }

    /// <summary>
    /// Loads the identity whose certificate thumbprint is recorded in <paramref name="referencePath"/>, creating it on
    /// first use. The certificate lives in the personal store of <paramref name="location"/>, and its private key
    /// cannot be exported.
    /// </summary>
    /// <exception cref="CryptographicException">A server's recorded identity has its key in the TPM.</exception>
    public static Identity LoadOrCreate(string referencePath, string commonName, StoreLocation location, IdentityRole role)
    {
        using var store = new X509Store(StoreName.My, location);
        store.Open(OpenFlags.ReadWrite);
        if (Thumbprint(referencePath) is { } thumbprint && Find(store, thumbprint) is { } found)
        {
            if (role == IdentityRole.Server && found.KeyProvider == TpmProvider)
            {
                found.Dispose();
                throw new CryptographicException($"The identity in {referencePath} has its key in the TPM, which a host cannot use; choose another data directory.");
            }

            return found;
        }

        var certificate = Create(commonName, location == StoreLocation.LocalMachine, role == IdentityRole.Client);
        store.Add(certificate);
        File.WriteAllText(referencePath, certificate.Thumbprint);
        return new Identity(certificate, ProviderOf(certificate));
    }

    /// <summary>Deletes the identity recorded in <paramref name="referencePath"/>: its key, its certificate and the record.</summary>
    public static void Delete(string referencePath, StoreLocation location)
    {
        if (Thumbprint(referencePath) is not { } thumbprint)
            return;

        using var store = new X509Store(StoreName.My, location);
        store.Open(OpenFlags.ReadWrite);
        foreach (var certificate in store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false))
        {
            using (certificate)
            {
                using (var key = certificate.GetECDsaPrivateKey() as ECDsaCng)
                    key?.Key.Delete();

                store.Remove(certificate);
            }
        }

        File.Delete(referencePath);
    }

    /// <summary>An identity that is never stored, with an exportable key, for tests.</summary>
    public static Identity CreateEphemeral(string commonName)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = SelfSigned(commonName, key);

        // Schannel needs the key in a key container, not an ephemeral key, so load it from PKCS#12.
        return new Identity(X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null), "PKCS#12");
    }

    private static string? Thumbprint(string referencePath) => File.Exists(referencePath) ? File.ReadAllText(referencePath).Trim() : null;

    private static Identity? Find(X509Store store, string thumbprint)
    {
        X509Certificate2? found = null;
        foreach (var certificate in store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false))
        {
            if (found is null && certificate.HasPrivateKey)
                found = certificate;
            else
                certificate.Dispose();
        }

        if (found is null)
            return null;

        try
        {
            return new Identity(found, ProviderOf(found));
        }
        catch (CryptographicException)
        {
            // The key is gone (a cleared TPM, a deleted key file), so the certificate is useless.
            store.Remove(found);
            found.Dispose();
            return null;
        }
    }

    private static X509Certificate2 Create(string commonName, bool machine, bool useTpm)
    {
        var name = $"Quadrant {Guid.NewGuid():N}";
        using var key = CreateKey(name, machine, useTpm);
        using var ecdsa = new ECDsaCng(key);
        var certificate = SelfSigned(commonName, ecdsa);
        certificate.FriendlyName = $"Quadrant ({commonName})";
        return certificate;
    }

    private static CngKey CreateKey(string name, bool machine, bool useTpm)
    {
        var parameters = new CngKeyCreationParameters
        {
            KeyCreationOptions = machine ? CngKeyCreationOptions.MachineKey : CngKeyCreationOptions.None,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Signing,
            Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
        };

        if (useTpm)
        {
            try
            {
                parameters.Provider = new CngProvider(TpmProvider);
                return CngKey.Create(CngAlgorithm.ECDsaP256, name, parameters);
            }
            catch (CryptographicException)
            {
                // No TPM, or one without P-256.
                parameters.Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
            }
        }

        return CngKey.Create(CngAlgorithm.ECDsaP256, name, parameters);
    }

    private static X509Certificate2 SelfSigned(string commonName, ECDsa key)
    {
        var request = new CertificateRequest(new X500DistinguishedName($"CN={commonName}"), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], critical: false));
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-1), now.AddYears(30));
    }

    private static string ProviderOf(X509Certificate2 certificate)
    {
        using var key = certificate.GetECDsaPrivateKey() as ECDsaCng ?? throw new CryptographicException("The certificate has no CNG ECDSA key.");
        return key.Key.Provider?.Provider ?? "";
    }

    public void Dispose() => Certificate.Dispose();
}
