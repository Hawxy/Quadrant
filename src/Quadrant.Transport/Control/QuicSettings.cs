using System.Net.Quic;
using System.Net.Security;

namespace Quadrant.Transport.Control;

/// <summary>QUIC settings both ends share.</summary>
public static class QuicSettings
{
    public const int DefaultPort = 47600;

    public static readonly SslApplicationProtocol Protocol = new("quadrant/1");

    public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long the host waits for the PIN once it shows it.</summary>
    public static readonly TimeSpan PairingTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Transfers (<see cref="PeerConnection.OpenTransferAsync"/>) the peer may have open at once.</summary>
    public const int MaxTransfers = 4;

    public static void Apply(QuicConnectionOptions options)
    {
        options.MaxInboundUnidirectionalStreams = MaxTransfers;
        options.DefaultStreamErrorCode = 1;
        options.DefaultCloseErrorCode = 2;
        options.IdleTimeout = IdleTimeout;
        options.KeepAliveInterval = KeepAlive;
        options.HandshakeTimeout = HandshakeTimeout;
    }

    /// <summary>Closes the control stream, if any, then the connection.</summary>
    public static async ValueTask CloseAsync(QuicConnection connection, ControlChannel? control)
    {
        if (control is not null)
            await control.DisposeAsync().ConfigureAwait(false);

        await connection.CloseAsync(0).ConfigureAwait(false);
        await connection.DisposeAsync().ConfigureAwait(false);
    }

    public static void EnsureSupported()
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QUIC is unavailable: msquic.dll could not be loaded.");
    }
}
