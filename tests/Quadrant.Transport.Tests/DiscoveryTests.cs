using Quadrant.Transport.Discovery;

namespace Quadrant.Transport.Tests;

/// <summary>Advertising and browsing through the local mDNS responder.</summary>
[NotInParallel]
public class DiscoveryTests
{
    private static readonly string Fingerprint = new string('A', 56) + "12345678";
    private static readonly string LateFingerprint = new string('B', 56) + "12345678";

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

    [Test]
    public async Task A_running_browse_finds_a_host_that_starts_advertising_later_and_loses_it_when_it_stops()
    {
        var found = new List<DiscoveredHost>();
        var lost = new List<string>();
        using (var browser = new HostBrowser())
        {
            browser.Found += host => { lock (found) found.Add(host); };
            browser.Lost += instance => { lock (lost) lost.Add(instance); };

            // Past the browse's first queries, so only the host's own announcement can make it known.
            await Task.Delay(HostBrowser.RefreshInterval * 2);
            DiscoveredHost host;
            using (var advertiser = new HostAdvertiser())
            {
                advertiser.Advertise("late discovery test", LateFingerprint, 47998, pairingOpen: false);
                host = await WaitFor(found, h => h.Fingerprint == LateFingerprint, TimeSpan.FromSeconds(15));
                await Assert.That(host.Address).EndsWith(":47998");
            }

            var deadline = DateTime.UtcNow + HostBrowser.ExpireAfter + (HostBrowser.RefreshInterval * 2);
            while (DateTime.UtcNow < deadline && !Contains(lost, host.Instance))
                await Task.Delay(100);

            await Assert.That(Contains(lost, host.Instance)).IsTrue();
            await Assert.That(browser.Hosts.Any(h => h.Fingerprint == LateFingerprint)).IsFalse();
        }

        static bool Contains(List<string> list, string item)
        {
            lock (list)
                return list.Contains(item, StringComparer.OrdinalIgnoreCase);
        }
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
