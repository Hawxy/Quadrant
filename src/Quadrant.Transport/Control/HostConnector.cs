using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Quadrant.Protocol;
using Quadrant.Transport.Security;

namespace Quadrant.Transport.Control;

/// <summary>A connection from the client to an authenticated host.</summary>
public sealed class ClientConnection(QuicConnection connection, ControlChannel control, string hostName, string hostFingerprint, bool paired) : IAsyncDisposable
{
    public ControlChannel Control { get; } = control;

    public string HostName { get; } = hostName;

    public string HostFingerprint { get; } = hostFingerprint;

    /// <summary>True when this connection paired with the host.</summary>
    public bool Paired { get; } = paired;

    public IPEndPoint RemoteEndPoint => connection.RemoteEndPoint;

    public async ValueTask DisposeAsync()
    {
        await Control.DisposeAsync().ConfigureAwait(false);
        await connection.CloseAsync(0).ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Connects the client to a host. A host whose certificate is in the client's trust store is accepted as is; an
/// unknown host is only accepted after PIN pairing, which then adds it to the store.
/// </summary>
public static class HostConnector
{
    /// <param name="host">A host name or IP address, optionally with ":port".</param>
    /// <param name="pin">The PIN the host shows, for pairing; null connects only to an already paired host.</param>
    public static async Task<ClientConnection> ConnectAsync(string host, Identity identity, TrustStore hosts, string clientName, int? pin, CancellationToken cancellationToken = default)
    {
        QuicSettings.EnsureSupported();
        var endPoint = await ResolveAsync(host, cancellationToken).ConfigureAwait(false);
        X509Certificate? hostCertificate = null;
        var options = new QuicClientConnectionOptions
        {
            RemoteEndPoint = endPoint,
            ClientAuthenticationOptions = new SslClientAuthenticationOptions
            {
                ApplicationProtocols = [QuicSettings.Protocol],
                TargetHost = "quadrant",
                ClientCertificates = [identity.Certificate],
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    hostCertificate = certificate;
                    return certificate is not null;
                },
            },
        };
        QuicSettings.Apply(options);

        var connection = await QuicConnection.ConnectAsync(options, cancellationToken).ConfigureAwait(false);
        ControlChannel? control = null;
        try
        {
            var hostFingerprint = Identity.FingerprintOf(connection.RemoteCertificate ?? hostCertificate ?? throw new ControlProtocolException("The host presented no certificate."));
            var known = hosts.TryGet(hostFingerprint, out _);
            control = new ControlChannel(await connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken).ConfigureAwait(false));
            await control.SendAsync(new Hello(ControlMessage.ProtocolVersion, clientName, RequestPairing: !known), cancellationToken).ConfigureAwait(false);

            var reply = await control.ReceiveAsync(cancellationToken).ConfigureAwait(false);
            switch (reply)
            {
                case Welcome welcome when known:
                    return new ClientConnection(connection, control, welcome.HostName, hostFingerprint, paired: false);
                case PairingRequired:
                    if (pin is not { } value)
                        throw new ControlProtocolException("The host requires pairing: enter the PIN it shows.");

                    if (!await PinPairing.RunClientAsync(control, value, hostFingerprint, identity.Fingerprint, cancellationToken).ConfigureAwait(false))
                        throw new ControlProtocolException("Pairing failed: the PIN did not match, or another machine is intercepting the connection.");

                    var result = await control.ReceiveAsync<PairResult>(cancellationToken).ConfigureAwait(false);
                    if (!result.Paired)
                        throw new ControlProtocolException("The host rejected the pairing.");

                    hosts.Add(hostFingerprint, result.HostName);
                    return new ClientConnection(connection, control, result.HostName, hostFingerprint, paired: true);
                case ErrorMessage error:
                    throw new ControlProtocolException(error.Message);
                default:
                    throw new ControlProtocolException($"Unexpected {reply.Type} from the host.");
            }
        }
        catch
        {
            if (control is not null)
                await control.DisposeAsync().ConfigureAwait(false);

            await connection.CloseAsync(0).ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<IPEndPoint> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        var port = QuicSettings.DefaultPort;
        var name = host;
        if (IPAddress.TryParse(host, out var literal))
            return new IPEndPoint(literal, port);

        if (IPEndPoint.TryParse(host, out var parsed) && parsed.Port != 0)
            return parsed;

        var colon = host.LastIndexOf(':');
        if (colon > 0 && int.TryParse(host.AsSpan(colon + 1), out var explicitPort))
        {
            name = host[..colon];
            port = explicitPort;
        }

        if (IPAddress.TryParse(name, out var address))
            return new IPEndPoint(address, port);

        var addresses = await Dns.GetHostAddressesAsync(name, cancellationToken).ConfigureAwait(false);
        foreach (var candidate in addresses)
        {
            if (candidate.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                return new IPEndPoint(candidate, port);
        }

        throw new ControlProtocolException($"'{name}' did not resolve to an address.");
    }
}
