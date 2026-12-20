using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Quadrant.Transport.Media;

/// <summary>Sends datagrams; implemented by the host media channel and by test harnesses.</summary>
public interface IDatagramSender
{
    void Send(ReadOnlySpan<byte> datagram);

    /// <summary>Sends back-to-back datagrams of <paramref name="datagramLength"/> bytes each; the last may be shorter.</summary>
    void SendBatch(ReadOnlySpan<byte> datagrams, int datagramLength)
    {
        for (var offset = 0; offset < datagrams.Length; offset += datagramLength)
            Send(datagrams.Slice(offset, Math.Min(datagramLength, datagrams.Length - offset)));
    }
}

/// <summary>
/// A dual-stack UDP socket for media. The socket is non-blocking: a receive takes a datagram already queued without
/// polling first, and a send waits for buffer room. A batch of equal-sized datagrams goes out in one call, which the
/// stack splits (UDP segmentation offload). Sending and receiving use caller-owned buffers and
/// <see cref="SocketAddress"/> objects, so neither allocates. Any thread may send; one thread receives.
/// </summary>
public sealed unsafe partial class MediaSocket : IDisposable
{
    /// <summary>The most bytes <see cref="SendSegmented"/> sends in one call.</summary>
    public const int MaxBatchBytes = 65_000;

    // Windows reports an ICMP port-unreachable as a reset on the next receive unless this is turned off.
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private const int BufferBytes = 4 * 1024 * 1024;
    private const int SendWaitMicros = 10_000;
    private const int IpProtoUdp = 17;
    private const int UdpSendMsgSize = 2;

    // Winsock error codes.
    private const int InvalidArgument = 10022;
    private const int WouldBlock = 10035;
    private const int MessageSize = 10040;
    private const int ProtocolOption = 10042;
    private const int NotSupported = 10045;
    private const int ConnectionReset = 10054;

    private readonly Socket _socket;
    private readonly nint _handle;
    private volatile bool _segmentation = true;

    public MediaSocket(int port = 0)
    {
        _socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true };
        try
        {
            _socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
            _socket.SendBufferSize = BufferBytes;
            _socket.ReceiveBufferSize = BufferBytes;
            _socket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
            _socket.Blocking = false;
            _handle = _socket.Handle;
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    public int Port => ((IPEndPoint)_socket.LocalEndPoint!).Port;

    /// <summary>False once the stack refused segmentation offload; batches then go out one datagram at a time.</summary>
    public bool SegmentationOffload => _segmentation;

    /// <summary>An address this socket can send to: IPv4 addresses become IPv4-mapped IPv6.</summary>
    public static SocketAddress AddressOf(IPAddress address, int port) =>
        new IPEndPoint(address.AddressFamily == AddressFamily.InterNetwork ? address.MapToIPv6() : address, port).Serialize();

    /// <summary>A buffer for <see cref="Receive"/> to write the sender's address into.</summary>
    public static SocketAddress NewAddress() => new(AddressFamily.InterNetworkV6);

    public void Send(ReadOnlySpan<byte> datagram, SocketAddress to)
    {
        fixed (byte* data = datagram)
        fixed (byte* name = to.Buffer.Span)
        {
            while (SendTo(_handle, data, datagram.Length, 0, name, to.Size) < 0)
                WaitToSend(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>
    /// Sends back-to-back datagrams of <paramref name="segmentSize"/> bytes each, the last possibly shorter, at most
    /// <see cref="MaxBatchBytes"/> in all, in one call where the stack can split them.
    /// </summary>
    public void SendSegmented(ReadOnlySpan<byte> datagrams, int segmentSize, SocketAddress to)
    {
        if (datagrams.Length > MaxBatchBytes)
            throw new ArgumentException($"A batch carries at most {MaxBatchBytes} bytes.", nameof(datagrams));

        if (datagrams.Length <= segmentSize || !_segmentation)
        {
            SendEach(datagrams, segmentSize, to);
            return;
        }

        // One WSACMSGHDR (length, level, type) followed by the segment size, both aligned to the pointer size.
        var header = Align(sizeof(nuint) + (2 * sizeof(int)));
        var control = stackalloc byte[header + Align(sizeof(uint))];
        *(nuint*)control = (nuint)(header + sizeof(uint));
        *(int*)(control + sizeof(nuint)) = IpProtoUdp;
        *(int*)(control + sizeof(nuint) + sizeof(int)) = UdpSendMsgSize;
        *(uint*)(control + header) = (uint)segmentSize;

        fixed (byte* data = datagrams)
        fixed (byte* name = to.Buffer.Span)
        {
            var buffer = new WsaBuf { Length = (uint)datagrams.Length, Buffer = data };
            var message = new WsaMsg
            {
                Name = name,
                NameLength = to.Size,
                Buffers = &buffer,
                BufferCount = 1,
                Control = new WsaBuf { Length = (uint)(header + Align(sizeof(uint))), Buffer = control },
            };

            uint sent;
            while (WsaSendMsg(_handle, &message, 0, &sent, 0, 0) != 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error is InvalidArgument or ProtocolOption or NotSupported)
                {
                    _segmentation = false;
                    SendEach(datagrams, segmentSize, to);
                    return;
                }

                WaitToSend(error);
            }
        }
    }

    /// <summary>Waits up to <paramref name="timeoutMicros"/> for a datagram; returns its length, or 0 on timeout.</summary>
    public int Receive(Span<byte> buffer, SocketAddress from, int timeoutMicros)
    {
        var length = TryReceive(buffer, from);
        if (length >= 0)
            return length;

        if (!_socket.Poll(timeoutMicros, SelectMode.SelectRead))
            return 0;

        return Math.Max(TryReceive(buffer, from), 0);
    }

    /// <summary>The length of a datagram already queued, 0 for one that was dropped (too large, or an ICMP report), or -1 when none is.</summary>
    private int TryReceive(Span<byte> buffer, SocketAddress from)
    {
        var size = from.Buffer.Length;
        int length;
        fixed (byte* data = buffer)
        fixed (byte* name = from.Buffer.Span)
            length = ReceiveFrom(_handle, data, buffer.Length, 0, name, &size);

        if (length >= 0)
        {
            from.Size = size;
            return length;
        }

        var error = Marshal.GetLastPInvokeError();
        return error switch
        {
            WouldBlock => -1,
            MessageSize or ConnectionReset => 0,
            _ => throw new SocketException(error),
        };
    }

    private void SendEach(ReadOnlySpan<byte> datagrams, int segmentSize, SocketAddress to)
    {
        for (var offset = 0; offset < datagrams.Length; offset += segmentSize)
            Send(datagrams.Slice(offset, Math.Min(segmentSize, datagrams.Length - offset)), to);
    }

    /// <summary>Waits for room in the send buffer; any error other than a full buffer is thrown.</summary>
    private void WaitToSend(int error)
    {
        if (error != WouldBlock)
            throw new SocketException(error);

        _socket.Poll(SendWaitMicros, SelectMode.SelectWrite);
    }

    private static int Align(int size) => (size + sizeof(nuint) - 1) & ~(sizeof(nuint) - 1);

    public void Dispose() => _socket.Dispose();

    [LibraryImport("ws2_32.dll", EntryPoint = "sendto", SetLastError = true)]
    private static partial int SendTo(nint socket, byte* buffer, int length, int flags, byte* to, int toLength);

    [LibraryImport("ws2_32.dll", EntryPoint = "recvfrom", SetLastError = true)]
    private static partial int ReceiveFrom(nint socket, byte* buffer, int length, int flags, byte* from, int* fromLength);

    [LibraryImport("ws2_32.dll", EntryPoint = "WSASendMsg", SetLastError = true)]
    private static partial int WsaSendMsg(nint socket, WsaMsg* message, uint flags, uint* sent, nint overlapped, nint completion);

    private struct WsaBuf
    {
        public uint Length;
        public byte* Buffer;
    }

    private struct WsaMsg
    {
        public byte* Name;
        public int NameLength;
        public WsaBuf* Buffers;
        public uint BufferCount;
        public WsaBuf Control;
        public uint Flags;
    }
}
