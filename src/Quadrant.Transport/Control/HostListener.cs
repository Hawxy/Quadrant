using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Quadrant.Protocol;
using Quadrant.Transport.Security;

namespace Quadrant.Transport.Control;

/// <summary>A client pairing with the host now, and the PIN the host shows for it, as people read it.</summary>
public sealed record PairingAttempt(string ClientName, string Pin);

/// <summary>
/// Whether the host accepts new clients, and the client pairing now. Each attempt gets a PIN of its own, which the
/// host shows only while that attempt runs. Pairing closes by itself after <see cref="Lifetime"/> and after
/// <see cref="MaxFailures"/> failed attempts, so the PIN cannot be guessed by trying again and again.
/// </summary>
public sealed class PairingWindow
{
    /// <summary>How long pairing stays open, unless it was opened without a limit.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>Failed attempts after which pairing closes until it is opened again.</summary>
    public const int MaxFailures = 3;

    private readonly Lock _lock = new();
    private bool _open;
    private PairingAttempt? _attempt;
    private int _failures;
    private int _generation;
    private Timer? _expiry;

    /// <summary>Raised when pairing opens or closes, and when an attempt starts or ends.</summary>
    public event Action? Changed;

    public bool IsOpen
    {
        get
        {
            lock (_lock)
                return _open;
        }
    }

    public PairingAttempt? Attempt
    {
        get
        {
            lock (_lock)
                return _attempt;
        }
    }

    /// <summary>Opens pairing for <see cref="Lifetime"/>.</summary>
    public void Open() => Open(Lifetime);

    /// <summary>Opens pairing for <paramref name="lifetime"/>, or until it is closed when null, with no failed attempts yet.</summary>
    public void Open(TimeSpan? lifetime)
    {
        lock (_lock)
        {
            var generation = ++_generation;
            _failures = 0;
            _expiry?.Dispose();
            _expiry = lifetime is { } after ? new Timer(_ => Expire(generation), null, after, Timeout.InfiniteTimeSpan) : null;
            if (_open)
                return;

            _open = true;
        }

        Changed?.Invoke();
    }

    public void Close()
    {
        lock (_lock)
        {
            if (!_open)
                return;

            ShutUnderLock();
        }

        Changed?.Invoke();
    }

    /// <summary>Starts an attempt with a new PIN; null when pairing is closed.</summary>
    internal int? Begin(string clientName)
    {
        var pin = PinPairing.NewPin();
        lock (_lock)
        {
            if (!_open)
                return null;

            _attempt = new PairingAttempt(clientName, PinPairing.Format(pin));
        }

        Changed?.Invoke();
        return pin;
    }

    /// <summary>Ends the attempt; a failed one counts toward <see cref="MaxFailures"/>.</summary>
    internal void End(bool paired)
    {
        lock (_lock)
        {
            _attempt = null;
            if (!paired && ++_failures >= MaxFailures && _open)
                ShutUnderLock();
        }

        Changed?.Invoke();
    }

    /// <summary>Closes pairing if it is still the opening that <paramref name="generation"/> started.</summary>
    private void Expire(int generation)
    {
        lock (_lock)
        {
            if (generation != _generation || !_open)
                return;

            ShutUnderLock();
        }

        Changed?.Invoke();
    }

    private void ShutUnderLock()
    {
        _open = false;
        _generation++;
        _expiry?.Dispose();
        _expiry = null;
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

    public ValueTask DisposeAsync() => QuicSettings.CloseAsync(connection, Control);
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
                await PairAsync(control, hello.ClientName, certificate, clientFingerprint, timeout).ConfigureAwait(false);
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
                await control.SendErrorAsync(reason).ConfigureAwait(false);

            await QuicSettings.CloseAsync(connection, control).ConfigureAwait(false);
        }
    }

    /// <param name="timeout">Extended to <see cref="QuicSettings.PairingTimeout"/>, since a person reads the PIN off the host and types it into the client.</param>
    private async Task PairAsync(ControlChannel control, string clientName, X509Certificate clientCertificate, string clientFingerprint, CancellationTokenSource timeout)
    {
        // One pairing at a time, so the host shows one PIN.
        if (!await _pairing.WaitAsync(0, timeout.Token).ConfigureAwait(false))
            throw new ControlProtocolException("Another PC is pairing with this host; try again.");

        try
        {
            if (_options.Pairing.Begin(clientName) is not { } pin)
                throw new ControlProtocolException("This PC is not paired with the host, and pairing is turned off on the host.");

            var paired = false;
            try
            {
                timeout.CancelAfter(QuicSettings.PairingTimeout);
                await control.SendAsync(new PairingRequired(), timeout.Token).ConfigureAwait(false);
                var ok = await PinPairing.RunHostAsync(control, pin, _options.Identity.Fingerprint, clientFingerprint, timeout.Token).ConfigureAwait(false);
                await control.SendAsync(new PairResult(ok, _options.HostName), timeout.Token).ConfigureAwait(false);
                if (!ok)
                    throw new ControlProtocolException("Pairing failed: the PIN did not match.");

                _options.Clients.Add(clientCertificate, clientName);
                paired = true;
            }
            finally
            {
                _options.Pairing.End(paired);
            }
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
