using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Threading.Channels;
using Quadrant.Protocol;
using Quadrant.Transport.Security;

namespace Quadrant.Transport.Control;

/// <summary>
/// Whether the host accepts new clients, and the PIN it shows for them. A PIN is good for one attempt: it changes
/// after every pairing, successful or not.
/// </summary>
public sealed class PairingWindow
{
    private readonly Lock _lock = new();
    private int? _pin;

    /// <summary>Raised with the new PIN, or null when pairing closes.</summary>
    public event Action<string?>? PinChanged;

    public string? Pin
    {
        get
        {
            lock (_lock)
                return _pin is { } pin ? PinPairing.Format(pin) : null;
        }
    }

    public void Open() => Set(PinPairing.NewPin());

    public void Close() => Set(null);

    /// <summary>Takes the current PIN for one attempt and shows the next one; null when pairing is closed.</summary>
    internal int? Take()
    {
        int pin;
        int next;
        lock (_lock)
        {
            if (_pin is not { } current)
                return null;

            pin = current;
            next = PinPairing.NewPin();
            _pin = next;
        }

        PinChanged?.Invoke(PinPairing.Format(next));
        return pin;
    }

    private void Set(int? pin)
    {
        lock (_lock)
            _pin = pin;

        PinChanged?.Invoke(pin is { } value ? PinPairing.Format(value) : null);
    }
}

public sealed record HostListenerOptions(Identity Identity, TrustStore Clients, string HostName, PairingWindow Pairing)
{
    public int Port { get; init; } = QuicSettings.DefaultPort;
}

/// <summary>An authenticated client connection on the host; the control stream is past its handshake.</summary>
public sealed class HostConnection(QuicConnection connection, ControlChannel control, string clientName, string clientFingerprint, bool paired) : IAsyncDisposable
{
    public ControlChannel Control { get; } = control;

    public string ClientName { get; } = clientName;

    public string ClientFingerprint { get; } = clientFingerprint;

    /// <summary>True when this connection paired the client.</summary>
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
/// The host's QUIC listener. Each connection must present a client certificate. A trusted certificate gets
/// <see cref="Welcome"/>; an unknown one, or a client that asks, gets PIN pairing while the pairing window is open.
/// Handshakes run concurrently, so a slow or hostile peer does not hold up others.
/// </summary>
public sealed class HostListener : IAsyncDisposable
{
    private readonly QuicListener _listener;
    private readonly HostListenerOptions _options;
    private readonly Channel<HostConnection> _accepted = Channel.CreateUnbounded<HostConnection>();
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _pairing = new(1, 1);
    private readonly Task _acceptLoop;

    private HostListener(QuicListener listener, HostListenerOptions options)
    {
        _listener = listener;
        _options = options;
        _acceptLoop = AcceptLoop();
    }

    public IPEndPoint LocalEndPoint => _listener.LocalEndPoint;

    /// <summary>Handshake failures, for logging; raised on a thread-pool thread.</summary>
    public event Action<IPEndPoint, string>? Rejected;

    public static async Task<HostListener> StartAsync(HostListenerOptions options, CancellationToken cancellationToken = default)
    {
        QuicSettings.EnsureSupported();
        var protocols = new List<SslApplicationProtocol> { QuicSettings.Protocol };
        var listener = await QuicListener.ListenAsync(new QuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.IPv6Any, options.Port),
            ApplicationProtocols = protocols,
            ConnectionOptionsCallback = (_, _, _) =>
            {
                var connection = new QuicServerConnectionOptions
                {
                    MaxInboundBidirectionalStreams = 1,
                    MaxInboundUnidirectionalStreams = 0,
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions
                    {
                        ApplicationProtocols = protocols,
                        ServerCertificate = options.Identity.Certificate,
                        ClientCertificateRequired = true,

                        // Trust comes from pinning or pairing after the handshake, not from a certificate chain.
                        RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null,
                    },
                };
                QuicSettings.Apply(connection);
                return ValueTask.FromResult(connection);
            },
        }, cancellationToken).ConfigureAwait(false);
        return new HostListener(listener, options);
    }

    public ValueTask<HostConnection> AcceptAsync(CancellationToken cancellationToken = default) => _accepted.Reader.ReadAsync(cancellationToken);

    private async Task AcceptLoop()
    {
        while (!_stopping.IsCancellationRequested)
        {
            QuicConnection connection;
            try
            {
                connection = await _listener.AcceptConnectionAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e) when (e is QuicException or System.Security.Authentication.AuthenticationException)
            {
                continue;
            }

            _ = HandshakeAsync(connection);
        }

        _accepted.Writer.TryComplete();
    }

    private async Task HandshakeAsync(QuicConnection connection)
    {
        ControlChannel? control = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        timeout.CancelAfter(QuicSettings.HandshakeTimeout);
        try
        {
            var stream = await connection.AcceptInboundStreamAsync(timeout.Token).ConfigureAwait(false);
            control = new ControlChannel(stream);
            var hello = await control.ReceiveAsync<Hello>(timeout.Token).ConfigureAwait(false);
            if (hello.Version != ControlMessage.ProtocolVersion)
                throw new ControlProtocolException($"The client speaks protocol {hello.Version}; this host speaks {ControlMessage.ProtocolVersion}.");

            if (connection.RemoteCertificate is not { } certificate)
                throw new ControlProtocolException("The client presented no certificate.");

            var clientFingerprint = Identity.FingerprintOf(certificate);
            var paired = false;
            if (hello.RequestPairing || !_options.Clients.TryGet(clientFingerprint, out _))
            {
                await PairAsync(control, hello.ClientName, clientFingerprint, timeout.Token).ConfigureAwait(false);
                paired = true;
            }
            else
            {
                await control.SendAsync(new Welcome(_options.HostName), timeout.Token).ConfigureAwait(false);
            }

            await _accepted.Writer.WriteAsync(new HostConnection(connection, control, hello.ClientName, clientFingerprint, paired), _stopping.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is ControlProtocolException or QuicException or OperationCanceledException or EndOfStreamException or InvalidDataException or IOException)
        {
            var reason = e is OperationCanceledException ? "The handshake timed out." : e.Message;
            Rejected?.Invoke(connection.RemoteEndPoint, reason);
            if (control is not null)
            {
                await control.SendErrorAsync(reason).ConfigureAwait(false);
                await control.DisposeAsync().ConfigureAwait(false);
            }

            await connection.CloseAsync(0).ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task PairAsync(ControlChannel control, string clientName, string clientFingerprint, CancellationToken cancellationToken)
    {
        // One pairing at a time, so each attempt uses up its own PIN.
        if (!await _pairing.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new ControlProtocolException("Another client is pairing with this host; try again.");

        try
        {
            if (_options.Pairing.Take() is not { } pin)
                throw new ControlProtocolException("This client is not paired with the host, and pairing is not open on the host.");

            await control.SendAsync(new PairingRequired(), cancellationToken).ConfigureAwait(false);
            var ok = await PinPairing.RunHostAsync(control, pin, _options.Identity.Fingerprint, clientFingerprint, cancellationToken).ConfigureAwait(false);
            await control.SendAsync(new PairResult(ok, _options.HostName), cancellationToken).ConfigureAwait(false);
            if (!ok)
                throw new ControlProtocolException("Pairing failed: the PIN did not match.");

            _options.Clients.Add(clientFingerprint, clientName);
        }
        finally
        {
            _pairing.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _listener.DisposeAsync().ConfigureAwait(false);
        await _acceptLoop.ConfigureAwait(false);
        while (_accepted.Reader.TryRead(out var connection))
            await connection.DisposeAsync().ConfigureAwait(false);

        _stopping.Dispose();
        _pairing.Dispose();
    }
}
