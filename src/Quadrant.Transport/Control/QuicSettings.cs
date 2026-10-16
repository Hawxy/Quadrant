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

    public static void Apply(QuicConnectionOptions options)
    {
        options.DefaultStreamErrorCode = 1;
        options.DefaultCloseErrorCode = 2;
        options.IdleTimeout = IdleTimeout;
        options.KeepAliveInterval = KeepAlive;
        options.HandshakeTimeout = HandshakeTimeout;
    }

    public static void EnsureSupported()
    {
        if (!QuicListener.IsSupported)
            throw new PlatformNotSupportedException("QUIC is unavailable: msquic.dll could not be loaded.");
    }
}
