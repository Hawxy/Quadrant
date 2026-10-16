using System.Net;
using System.Net.Sockets;

namespace Quadrant.Transport.Media;

/// <summary>Sends one datagram; implemented by the media socket and by test harnesses.</summary>
public interface IDatagramSender
{
    void Send(ReadOnlySpan<byte> datagram);
}

/// <summary>
/// A dual-stack UDP socket for media. Sending and receiving use caller-owned buffers and <see cref="SocketAddress"/>
/// objects, so neither allocates. Any thread may send; one thread receives.
/// </summary>
public sealed class MediaSocket : IDisposable
{
    // Windows reports an ICMP port-unreachable as a reset on the next receive unless this is turned off.
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private const int BufferBytes = 4 * 1024 * 1024;

    private readonly Socket _socket;

    public MediaSocket(int port = 0)
    {
        _socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
        try
        {
            _socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            _socket.SendBufferSize = BufferBytes;
            _socket.ReceiveBufferSize = BufferBytes;
            _socket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    public int Port => ((IPEndPoint)_socket.LocalEndPoint!).Port;

    /// <summary>An address this socket can send to: IPv4 addresses become IPv4-mapped IPv6.</summary>
    public static SocketAddress AddressOf(IPAddress address, int port) =>
        new IPEndPoint(address.AddressFamily == AddressFamily.InterNetwork ? address.MapToIPv6() : address, port).Serialize();

    /// <summary>A buffer for <see cref="Receive"/> to write the sender's address into.</summary>
    public static SocketAddress NewAddress() => new(AddressFamily.InterNetworkV6);

    public void Send(ReadOnlySpan<byte> datagram, SocketAddress to) => _socket.SendTo(datagram, SocketFlags.None, to);

    /// <summary>Waits up to <paramref name="timeoutMicros"/> for a datagram; returns its length, or 0 on timeout.</summary>
    public int Receive(Span<byte> buffer, SocketAddress from, int timeoutMicros)
    {
        if (!_socket.Poll(timeoutMicros, SelectMode.SelectRead))
            return 0;

        try
        {
            return _socket.ReceiveFrom(buffer, SocketFlags.None, from);
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset)
        {
            return 0;
        }
    }

    public void Dispose() => _socket.Dispose();
}

/// <summary>Sends through a <see cref="MediaSocket"/> to a destination that can change while sending (the client's media address).</summary>
public sealed class SocketDatagramSender(MediaSocket socket) : IDatagramSender
{
    private SocketAddress? _destination;

    public SocketAddress? Destination
    {
        get => Volatile.Read(ref _destination);
        set => Volatile.Write(ref _destination, value);
    }

    /// <summary>Datagrams dropped because no destination was known yet.</summary>
    public long Unaddressed { get; private set; }

    public void Send(ReadOnlySpan<byte> datagram)
    {
        if (Destination is { } destination)
            socket.Send(datagram, destination);
        else
            Unaddressed++;
    }
}
