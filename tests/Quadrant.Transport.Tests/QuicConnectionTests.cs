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
        var knownHosts = new FileTrustStore(null);

        // The host shows a PIN only while a client is pairing.
        await Assert.That(host.Pairing.Attempt).IsNull();
        PairingAttempt? shown = null;
        var askPin = new PinPrompt(_ =>
        {
            shown = host.Pairing.Attempt;
            return Task.FromResult<int?>(int.Parse(shown!.Pin));
        });

        await using (var first = await HostConnector.ConnectAsync(host.Address, identity, knownHosts, "test client", askPin))
        {
            await using var accepted = await host.Listener.AcceptAsync();
            await Assert.That(shown?.ClientName).IsEqualTo("test client");
            await Assert.That(host.Pairing.Attempt).IsNull();
            await Assert.That(first.Paired).IsTrue();
            await Assert.That(first.HostName).IsEqualTo("test host");
            await Assert.That(first.HostFingerprint).IsEqualTo(host.Identity.Fingerprint);
            await Assert.That(accepted.Paired).IsTrue();
            await Assert.That(accepted.ClientFingerprint).IsEqualTo(identity.Fingerprint);
            await Assert.That(host.Clients.TryGet(identity.Fingerprint, out var peer)).IsTrue();
            await Assert.That(peer.Name).IsEqualTo("test client");
        }

        // Closing pairing does not lock out paired clients.
        host.Pairing.Close();
        await using var second = await HostConnector.ConnectAsync(host.Address, identity, knownHosts, "test client", askPin: null);
        await using var again = await host.Listener.AcceptAsync();
        await Assert.That(second.Paired).IsFalse();

        // The control stream works both ways once connected.
        await second.Control.SendAsync(new Ping(7));
        await Assert.That(((Ping)await again.Control.ReceiveAsync()).ClientMicros).IsEqualTo(7);
        await again.Control.SendAsync(new Pong(7, 8));
        await Assert.That(await second.Control.ReceiveAsync<Pong>()).IsEqualTo(new Pong(7, 8));
    }

    [Test]
    public async Task A_wrong_pin_is_rejected_and_the_next_attempt_gets_a_new_pin()
    {
        Skip.When(!QuicListener.IsSupported, "QUIC is not available.");
        await using var host = await HostFixture.StartAsync(openPairing: true);
        using var identity = Identity.CreateEphemeral("client");
        var pins = new List<int>();
        var askWrongPin = new PinPrompt(_ =>
        {
            var pin = int.Parse(host.Pairing.Attempt!.Pin);
            pins.Add(pin);
            return Task.FromResult<int?>((pin + 1) % PinPairing.MaxPin);
        });

        // Two PINs in a row match by chance once in a million runs.
        for (var i = 0; i < PairingWindow.MaxFailures; i++)
        {
            await Assert.That(host.Pairing.IsOpen).IsTrue();
            await Assert.That(async () => await HostConnector.ConnectAsync(host.Address, identity, new FileTrustStore(null), "c", askWrongPin))
                .Throws<ControlProtocolException>();
            await WaitForNoAttemptAsync(host.Pairing);
        }

        await Assert.That(pins[1]).IsNotEqualTo(pins[0]);
        await Assert.That(host.Clients.Peers.Count).IsEqualTo(0);
        await Assert.That(host.Pairing.IsOpen).IsFalse();
    }

    [Test]
    public async Task Pairing_closes_when_its_time_is_up()
    {
        var pairing = new PairingWindow();
        pairing.Open(TimeSpan.FromMilliseconds(50));
        await Assert.That(pairing.IsOpen).IsTrue();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (pairing.IsOpen && watch.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(10);

        await Assert.That(pairing.IsOpen).IsFalse();
    }

    [Test]
    public async Task A_client_refuses_another_paired_host_in_place_of_the_one_it_chose()
    {
        Skip.When(!QuicListener.IsSupported, "QUIC is not available.");
        await using var host = await HostFixture.StartAsync(openPairing: false);
        using var identity = Identity.CreateEphemeral("client");
        using var chosen = Identity.CreateEphemeral("chosen host");
        host.Clients.Add(identity.Certificate, "c");
        var hosts = new FileTrustStore(null);
        hosts.Add(host.Identity.Certificate, "test host");
        hosts.Add(chosen.Certificate, "chosen host");

        await Assert.That(async () => await HostConnector.ConnectAsync(host.Address, identity, hosts, "c", askPin: null, expectedFingerprint: chosen.Fingerprint))
            .Throws<HostMismatchException>();
        await using var right = await HostConnector.ConnectAsync(host.Address, identity, hosts, "c", askPin: null, expectedFingerprint: host.Identity.Fingerprint);
        await Assert.That(right.HostFingerprint).IsEqualTo(host.Identity.Fingerprint);
    }

    [Test]
    public async Task Clipboards_travel_both_ways_and_are_not_sent_twice()
    {
        Skip.When(!QuicListener.IsSupported, "QUIC is not available.");
        await using var host = await HostFixture.StartAsync(openPairing: false);
        using var identity = Identity.CreateEphemeral("client");
        host.Clients.Add(identity.Certificate, "c");
        var hosts = new FileTrustStore(null);
        hosts.Add(host.Identity.Certificate, "test host");
        await using var client = await HostConnector.ConnectAsync(host.Address, identity, hosts, "c", askPin: null);
        await using var accepted = await host.Listener.AcceptAsync();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var hostLink = new ClipboardLink();
        var clientLink = new ClipboardLink();
        var onHost = System.Threading.Channels.Channel.CreateUnbounded<ClipboardContent>();
        var onClient = System.Threading.Channels.Channel.CreateUnbounded<ClipboardContent>();
        var hostReceiving = hostLink.ReceiveAsync(accepted, c => onHost.Writer.WriteAsync(c).AsTask(), stop.Token);
        var clientReceiving = clientLink.ReceiveAsync(client, c => onClient.Writer.WriteAsync(c).AsTask(), stop.Token);

        // A large image the next copy overtakes, then the text that replaced it.
        var image = Clipboard(ClipboardContent.Image, 20_000_000);
        var text = Clipboard(ClipboardContent.Text, 64);
        var sendingImage = clientLink.SendAsync(client, image, stop.Token);
        await Assert.That(await clientLink.SendAsync(client, text, stop.Token)).IsTrue();
        await sendingImage;
        ClipboardContent last;
        do
            last = await onHost.Reader.ReadAsync(stop.Token);
        while (last.Items[0].Format != ClipboardContent.Text);

        await Assert.That(last.Items[0].Data.AsSpan().SequenceEqual(text.Items[0].Data)).IsTrue();
        await Assert.That(await clientLink.SendAsync(client, text, stop.Token)).IsFalse();

        // The host does not echo what it took, but sends what it copied.
        await Assert.That(await hostLink.SendAsync(accepted, text, stop.Token)).IsFalse();
        var html = Clipboard(ClipboardContent.Html, 1000);
        await Assert.That(await hostLink.SendAsync(accepted, html, stop.Token)).IsTrue();
        var received = await onClient.Reader.ReadAsync(stop.Token);
        await Assert.That(received.Items[0].Data.AsSpan().SequenceEqual(html.Items[0].Data)).IsTrue();
        await Assert.That(await clientLink.SendAsync(client, html, stop.Token)).IsFalse();

        await stop.CancelAsync();
        await Assert.That(async () => await hostReceiving).Throws<OperationCanceledException>();
        await Assert.That(async () => await clientReceiving).Throws<OperationCanceledException>();
    }

    private static ClipboardContent Clipboard(string format, int length) =>
        new([new ClipboardItem(format, [.. Enumerable.Range(0, length).Select(i => (byte)(i * 7))])]);

    [Test]
    public async Task Canceling_the_pin_prompt_ends_the_attempt_on_the_host()
    {
        Skip.When(!QuicListener.IsSupported, "QUIC is not available.");
        await using var host = await HostFixture.StartAsync(openPairing: true);
        using var identity = Identity.CreateEphemeral("client");

        await Assert.That(async () => await HostConnector.ConnectAsync(host.Address, identity, new FileTrustStore(null), "c", _ => Task.FromResult<int?>(null)))
            .Throws<PairingCanceledException>();
        await WaitForNoAttemptAsync(host.Pairing);
        await Assert.That(host.Pairing.IsOpen).IsTrue();
    }

    [Test]
    public async Task An_unknown_client_is_turned_away_while_pairing_is_closed()
    {
        Skip.When(!QuicListener.IsSupported, "QUIC is not available.");
        await using var host = await HostFixture.StartAsync(openPairing: false);
        using var identity = Identity.CreateEphemeral("client");

        var error = await Assert.That(async () => await HostConnector.ConnectAsync(host.Address, identity, new FileTrustStore(null), "c", _ => Task.FromResult<int?>(123_456)))
            .Throws<ControlProtocolException>();
        await Assert.That(error!.Message).Contains("pairing is turned off");
    }

    [Test]
    public async Task A_client_refuses_a_host_it_has_not_paired_with()
    {
        Skip.When(!QuicListener.IsSupported, "QUIC is not available.");
        await using var host = await HostFixture.StartAsync(openPairing: false);
        using var identity = Identity.CreateEphemeral("client");

        // The host trusts the client, but the client has no record of this host, so it asks to pair.
        host.Clients.Add(identity.Certificate, "c");
        await Assert.That(async () => await HostConnector.ConnectAsync(host.Address, identity, new FileTrustStore(null), "c", askPin: null))
            .Throws<ControlProtocolException>();
    }

    /// <summary>The host ends an attempt once it sees the client go, which can be just after the client gives up.</summary>
    private static async Task WaitForNoAttemptAsync(PairingWindow pairing)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (pairing.Attempt is not null && watch.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(10);

        await Assert.That(pairing.Attempt).IsNull();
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
            var clients = new FileTrustStore(null);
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
