using System.Net;
using System.Net.Sockets;
using Quadrant.Protocol;
using Quadrant.Transport.Control;
using Quadrant.Transport.Security;

namespace Quadrant.Transport.Tests;

public class PairingTests
{
    private const string HostPrint = "AAAA";
    private const string ClientPrint = "BBBB";

    [Test]
    public async Task The_same_pin_over_the_same_certificates_pairs()
    {
        var (host, client) = await RunAsync(123_456, 123_456, HostPrint, ClientPrint, HostPrint, ClientPrint);

        await Assert.That(host).IsTrue();
        await Assert.That(client).IsTrue();
    }

    [Test]
    [Arguments(123_456, 123_457)]
    [Arguments(0, 999_999)]
    [Arguments(524_288, 0)]
    public async Task A_different_pin_fails_on_both_sides(int hostPin, int clientPin)
    {
        var (host, client) = await RunAsync(hostPin, clientPin, HostPrint, ClientPrint, HostPrint, ClientPrint);

        await Assert.That(host).IsFalse();
        await Assert.That(client).IsFalse();
    }

    [Test]
    public async Task Certificates_seen_differently_fail_even_with_the_right_pin()
    {
        // What a machine in the middle causes: each side sees the attacker's certificate instead of its peer's.
        var (host, client) = await RunAsync(42, 42, HostPrint, "EVIL", "EVIL", ClientPrint);

        await Assert.That(host).IsFalse();
        await Assert.That(client).IsFalse();
    }

    [Test]
    public async Task Pins_parse_and_format_as_six_digits()
    {
        await Assert.That(PinPairing.Format(42)).IsEqualTo("000042");
        await Assert.That(PinPairing.TryParse("123 456", out var pin)).IsTrue();
        await Assert.That(pin).IsEqualTo(123_456);
        await Assert.That(PinPairing.TryParse("1234567", out _)).IsFalse();
        await Assert.That(PinPairing.TryParse("12a456", out _)).IsFalse();
    }

    private static async Task<(bool Host, bool Client)> RunAsync(int hostPin, int clientPin, string hostSeesHost, string hostSeesClient, string clientSeesHost, string clientSeesClient)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var clientSocket = new TcpClient();
        await clientSocket.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var hostSocket = await listener.AcceptTcpClientAsync();
        await using var hostChannel = new ControlChannel(hostSocket.GetStream());
        await using var clientChannel = new ControlChannel(clientSocket.GetStream());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var hostTask = PinPairing.RunHostAsync(hostChannel, hostPin, hostSeesHost, hostSeesClient, timeout.Token);
        var clientResult = await PinPairing.RunClientAsync(clientChannel, clientPin, clientSeesHost, clientSeesClient, timeout.Token);

        // A client that detects a mismatch stops without opening its commitment, so the host sees the stream close.
        if (!clientResult)
            clientSocket.Close();

        bool hostResult;
        try
        {
            hostResult = await hostTask;
        }
        catch (Exception e) when (e is EndOfStreamException or IOException or ControlProtocolException)
        {
            hostResult = false;
        }

        return (hostResult, clientResult);
    }
}
