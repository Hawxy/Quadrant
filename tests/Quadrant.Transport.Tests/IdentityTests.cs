using System.Diagnostics;
using System.Net.Quic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Quadrant.Transport.Control;
using Quadrant.Transport.Security;

namespace Quadrant.Transport.Tests;

/// <summary>Identities kept in the user's certificate store, with keys that cannot be exported.</summary>
[NotInParallel]
public class IdentityTests
{
    [Test]
    public async Task A_stored_identity_loads_again_and_its_key_cannot_be_exported()
    {
        using var directory = new TemporaryDirectory();
        var reference = Path.Combine(directory.Path, "identity.txt");
        try
        {
            string fingerprint;
            using (var created = Identity.LoadOrCreate(reference, "identity test", StoreLocation.CurrentUser, IdentityRole.Client))
                fingerprint = created.Fingerprint;

            using var loaded = Identity.LoadOrCreate(reference, "identity test", StoreLocation.CurrentUser, IdentityRole.Client);
            await Assert.That(loaded.Fingerprint).IsEqualTo(fingerprint);
            using var key = loaded.Certificate.GetECDsaPrivateKey()!;
            await Assert.That(() => key.ExportParameters(includePrivateParameters: true)).Throws<CryptographicException>();
            Console.WriteLine($"Key provider: {loaded.KeyProvider}");
        }
        finally
        {
            Identity.Delete(reference, StoreLocation.CurrentUser);
        }

        await Assert.That(File.Exists(reference)).IsFalse();
    }

    [Test]
    public async Task Stored_identities_pair_and_reconnect_over_quic()
    {
        Skip.When(!QuicListener.IsSupported, "QUIC is not available.");
        using var directory = new TemporaryDirectory();
        var hostReference = Path.Combine(directory.Path, "host.txt");
        var clientReference = Path.Combine(directory.Path, "client.txt");
        try
        {
            using var hostIdentity = Identity.LoadOrCreate(hostReference, "identity test host", StoreLocation.CurrentUser, IdentityRole.Server);
            using var clientIdentity = Identity.LoadOrCreate(clientReference, "identity test client", StoreLocation.CurrentUser, IdentityRole.Client);
            var pairing = new PairingWindow();
            pairing.Open();
            await using var listener = await HostListener.StartAsync(new HostListenerOptions(hostIdentity, new TrustStore(null), "test host", pairing) { Port = 0 });
            var address = $"127.0.0.1:{listener.LocalEndPoint.Port}";
            var hosts = new TrustStore(null);

            await using (var first = await HostConnector.ConnectAsync(address, clientIdentity, hosts, "c", int.Parse(pairing.Pin!)))
            {
                await using var accepted = await listener.AcceptAsync();
                await Assert.That(accepted.ClientFingerprint).IsEqualTo(clientIdentity.Fingerprint);
            }

            var watch = Stopwatch.StartNew();
            await using var second = await HostConnector.ConnectAsync(address, clientIdentity, hosts, "c", pin: null);
            await using var again = await listener.AcceptAsync();
            Console.WriteLine($"Reconnect with {clientIdentity.KeyProvider} keys: {watch.Elapsed.TotalMilliseconds:F0} ms");
            await Assert.That(second.HostFingerprint).IsEqualTo(hostIdentity.Fingerprint);
        }
        finally
        {
            Identity.Delete(hostReference, StoreLocation.CurrentUser);
            Identity.Delete(clientReference, StoreLocation.CurrentUser);
        }
    }

    [Test]
    public async Task A_prepared_directory_does_not_inherit_access()
    {
        using var directory = new TemporaryDirectory();
        var path = SecureDirectory.Prepare(Path.Combine(directory.Path, "data"));

        var security = new DirectoryInfo(path).GetAccessControl();
        await Assert.That(security.AreAccessRulesProtected).IsTrue();
        await Assert.That(security.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Count).IsEqualTo(3);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("quadrant-").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
