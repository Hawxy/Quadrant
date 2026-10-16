using System.Net.Quic;
using Quadrant.Protocol;
using Quadrant.Transport.Control;
using Quadrant.Transport.Security;

namespace Quadrant.Transport.Tests;

/// <summary>Host listener and client connector over loopback QUIC.</summary>
[NotInParallel]
public class QuicConnectionTests
{
    [Test]
    public async Task A_client_pairs_with_the_pin_then_reconnects_without_it()
    {
        Skip.When(!QuicListener.IsSupported, "QUIC is not available.");
        await using var host = await HostFixture.StartAsync(openPairing: true);
        using var identity = Identity.CreateEphemeral("client");
        var knownHosts = new TrustStore(null);
        var pin = int.Parse(host.Pairing.Pin!);

        await using (var first = await HostConnector.ConnectAsync(host.Address, identity, knownHosts, "test client", pin))
        {
            await using var accepted = await host.Listener.AcceptAsync();
            await Assert.That(first.Paired).IsTrue();
            await Assert.That(first.HostName).IsEqualTo("test host");
            await Assert.That(first.HostFingerprint).IsEqualTo(host.Identity.Fingerprint);
            await Assert.That(accepted.Paired).IsTrue();
            await Assert.That(accepted.ClientFingerprint).IsEqualTo(identity.Fingerprint);
            await Assert.That(host.Clients.TryGet(identity.Fingerprint, out var peer)).IsTrue();
            await Assert.That(peer.Name).IsEqualTo("test client");
        }

        // The PIN changes after every attempt, and closing pairing does not lock out paired clients.
        await Assert.That(host.Pairing.Pin).IsNotEqualTo(PinPairing.Format(pin));
        host.Pairing.Close();
        await using var second = await HostConnector.ConnectAsync(host.Address, identity, knownHosts, "test client", pin: null);
        await using var again = await host.Listener.AcceptAsync();
        await Assert.That(second.Paired).IsFalse();

        // The control stream works both ways once connected.
        await second.Control.SendAsync(new Ping(7));
        await Assert.That(((Ping)await again.Control.ReceiveAsync()).ClientMicros).IsEqualTo(7);
        await again.Control.SendAsync(new Pong(7, 8));
        await Assert.That(await second.Control.ReceiveAsync<Pong>()).IsEqualTo(new Pong(7, 8));
    }

    [Test]
    public async Task A_wrong_pin_is_rejected_and_changes_the_pin()
    {
        Skip.When(!QuicListener.IsSupported, "QUIC is not available.");
        await using var host = await HostFixture.StartAsync(openPairing: true);
        using var identity = Identity.CreateEphemeral("client");
        var pin = int.Parse(host.Pairing.Pin!);

        await Assert.That(async () => await HostConnector.ConnectAsync(host.Address, identity, new TrustStore(null), "c", (pin + 1) % PinPairing.MaxPin))
            .Throws<ControlProtocolException>();
        await Assert.That(host.Pairing.Pin).IsNotEqualTo(PinPairing.Format(pin));
        await Assert.That(host.Clients.Peers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task An_unknown_client_is_turned_away_while_pairing_is_closed()
    {
        Skip.When(!QuicListener.IsSupported, "QUIC is not available.");
        await using var host = await HostFixture.StartAsync(openPairing: false);
        using var identity = Identity.CreateEphemeral("client");

        var error = await Assert.That(async () => await HostConnector.ConnectAsync(host.Address, identity, new TrustStore(null), "c", 123_456))
            .Throws<ControlProtocolException>();
        await Assert.That(error!.Message).Contains("pairing is not open");
    }

    [Test]
    public async Task A_client_refuses_a_host_it_has_not_paired_with()
    {
        Skip.When(!QuicListener.IsSupported, "QUIC is not available.");
        await using var host = await HostFixture.StartAsync(openPairing: false);
        using var identity = Identity.CreateEphemeral("client");

        // The host trusts the client, but the client has no record of this host, so it asks to pair.
        host.Clients.Add(identity.Fingerprint, "c");
        await Assert.That(async () => await HostConnector.ConnectAsync(host.Address, identity, new TrustStore(null), "c", pin: null))
            .Throws<ControlProtocolException>();
    }

    private sealed class HostFixture : IAsyncDisposable
    {
        private HostFixture(Identity identity, TrustStore clients, PairingWindow pairing, HostListener listener)
        {
            Identity = identity;
            Clients = clients;
            Pairing = pairing;
            Listener = listener;
        }

        public Identity Identity { get; }

        public TrustStore Clients { get; }

        public PairingWindow Pairing { get; }

        public HostListener Listener { get; }

        public string Address => $"127.0.0.1:{Listener.LocalEndPoint.Port}";

        public static async Task<HostFixture> StartAsync(bool openPairing)
        {
            var identity = Identity.CreateEphemeral("host");
            var clients = new TrustStore(null);
            var pairing = new PairingWindow();
            if (openPairing)
                pairing.Open();

            var listener = await HostListener.StartAsync(new HostListenerOptions(identity, clients, "test host", pairing) { Port = 0 });
            return new HostFixture(identity, clients, pairing, listener);
        }

        public async ValueTask DisposeAsync()
        {
            await Listener.DisposeAsync();
            Identity.Dispose();
        }
    }
}
