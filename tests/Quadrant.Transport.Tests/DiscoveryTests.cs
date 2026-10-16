using Quadrant.Transport.Discovery;

namespace Quadrant.Transport.Tests;

/// <summary>Advertising and browsing through the local mDNS responder.</summary>
[NotInParallel]
public class DiscoveryTests
{
    private static readonly string Fingerprint = new string('A', 56) + "12345678";

    [Test]
    public async Task A_browser_finds_an_advertised_host_and_sees_it_change()
    {
        using var advertiser = new HostAdvertiser();
        advertiser.Failed += error => Console.WriteLine($"Registration failed: {error}");
        advertiser.Advertise("discovery test", Fingerprint, 47999, pairingOpen: false);

        var found = new List<DiscoveredHost>();
        using (var browser = new HostBrowser())
        {
            browser.Found += host => { lock (found) found.Add(host); };
            var host = await WaitFor(found, h => h.Fingerprint == Fingerprint, TimeSpan.FromSeconds(10));
            Console.WriteLine(host);
            await Assert.That(host.Name).IsEqualTo("discovery test");
            await Assert.That(host.Address).EndsWith(":47999");
            await Assert.That(host.PairingOpen).IsFalse();

            advertiser.Advertise("discovery test", Fingerprint, 47999, pairingOpen: true);
            var reopened = await WaitFor(found, h => h.Fingerprint == Fingerprint && h.PairingOpen, HostBrowser.RefreshInterval * 3);
            await Assert.That(reopened.Instance).IsEqualTo(host.Instance);
        }

        // Windows calls back once more for every cancelled browse and finished resolve, which frees each one.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (HostBrowser.PendingOperations > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(100);

        await Assert.That(HostBrowser.PendingOperations).IsEqualTo(0);
    }

    private static async Task<DiscoveredHost> WaitFor(List<DiscoveredHost> found, Func<DiscoveredHost, bool> match, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (found)
            {
                if (found.LastOrDefault(match) is { } host)
                    return host;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The host was not found.");
    }
}
