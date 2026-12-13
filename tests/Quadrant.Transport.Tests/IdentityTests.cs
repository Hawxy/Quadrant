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
            await using var listener = await HostListener.StartAsync(new HostListenerOptions(hostIdentity, new FileTrustStore(null), "test host", pairing) { Port = 0 });
            var address = $"127.0.0.1:{listener.LocalEndPoint.Port}";
            var hosts = new FileTrustStore(null);

            await using (var first = await HostConnector.ConnectAsync(address, clientIdentity, hosts, "c", _ => Task.FromResult<int?>(int.Parse(pairing.Attempt!.Pin))))
            {
                await using var accepted = await listener.AcceptAsync();
                await Assert.That(accepted.ClientFingerprint).IsEqualTo(clientIdentity.Fingerprint);
            }

            var watch = Stopwatch.StartNew();
            await using var second = await HostConnector.ConnectAsync(address, clientIdentity, hosts, "c", askPin: null);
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

    [Test]
    public async Task A_link_to_another_directory_is_not_prepared()
    {
        using var directory = new TemporaryDirectory();
        var target = Directory.CreateDirectory(Path.Combine(directory.Path, "target")).FullName;
        var link = Path.Combine(directory.Path, "data");
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { CreateNoWindow = true, RedirectStandardOutput = true })!)
            await mklink.WaitForExitAsync();

        await Assert.That(Directory.Exists(link)).IsTrue();
        await Assert.That(() => SecureDirectory.Prepare(link)).Throws<UnauthorizedAccessException>();
        await Assert.That(new DirectoryInfo(target).GetAccessControl().AreAccessRulesProtected).IsFalse();
    }

    [Test]
    public async Task A_trust_file_keeps_its_peers_and_reads_older_lines()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "hosts.txt");
        File.WriteAllLines(path, ["AA11\told host\t2026-01-01T00:00:00.0000000+00:00"]);
        using var peer = Identity.CreateEphemeral("host");

        new FileTrustStore(path).Add(peer.Certificate, "new\thost");

        var reloaded = new FileTrustStore(path);
        await Assert.That(reloaded.TryGet("aa11", out var old)).IsTrue();
        await Assert.That(old.Name).IsEqualTo("old host");
        await Assert.That(reloaded.TryGet(peer.Fingerprint, out var added)).IsTrue();
        await Assert.That(added.Name).IsEqualTo("new host");
        await Assert.That(reloaded.Remove(peer.Fingerprint)).IsTrue();
        await Assert.That(new FileTrustStore(path).Peers.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_certificate_trust_store_keeps_the_certificates_without_their_keys()
    {
        var storeName = $"Quadrant Test {Guid.NewGuid():N}";
        using var peer = Identity.CreateEphemeral("client");
        try
        {
            new CertificateTrustStore(storeName, StoreLocation.CurrentUser).Add(peer.Certificate, "test client");

            var reloaded = new CertificateTrustStore(storeName, StoreLocation.CurrentUser);
            await Assert.That(reloaded.TryGet(peer.Fingerprint, out var added)).IsTrue();
            await Assert.That(added.Name).IsEqualTo("test client");
            using (var store = new X509Store(storeName, StoreLocation.CurrentUser))
            {
                store.Open(OpenFlags.ReadOnly);
                await Assert.That(store.Certificates.Count).IsEqualTo(1);
                await Assert.That(store.Certificates[0].HasPrivateKey).IsFalse();
            }

            await Assert.That(reloaded.Remove(peer.Fingerprint)).IsTrue();
            await Assert.That(new CertificateTrustStore(storeName, StoreLocation.CurrentUser).Peers.Count).IsEqualTo(0);
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree($@"Software\Microsoft\SystemCertificates\{storeName}", throwOnMissingSubKey: false);
        }
    }
}
