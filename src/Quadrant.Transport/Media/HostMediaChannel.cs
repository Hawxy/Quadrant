using System.Diagnostics;
using System.Net;
using Quadrant.Interop;
using Quadrant.Protocol;

namespace Quadrant.Transport.Media;

/// <summary>Called on the host's media receive thread.</summary>
public interface IHostMediaEvents
{
    /// <summary>The client's media address became known or changed.</summary>
    void OnClientAddress(SocketAddress address);

    void OnFeedback(long intervalMicros, ReadOnlySpan<StreamFeedback> streams);

    void OnRecovery(byte stream, in RecoveryRequest request);
}

/// <summary>
/// The host's side of one session's media: senders for each stream's datagrams and a receive thread for the
/// client's hello, feedback and recovery datagrams. The client's address is learned from its first datagram that
/// authenticates, so it also works behind address translation. Client datagrams must arrive with rising sequence
/// numbers per type, which stops replays.
/// </summary>
public sealed class HostMediaChannel : IDisposable, IDatagramSender
{
    private const int ReceiveTimeoutMicros = 100_000;

    private readonly MediaSocket _socket;
    private readonly byte[] _hostToClientKey;
    private readonly PacketCipher _receiveCipher;
    private readonly PacketCipher _statusCipher;
    private readonly IHostMediaEvents _events;
    private readonly Thread _thread;
    private readonly ulong[] _statusSequence = new ulong[256];
    private readonly long[] _lastSequence = new long[256];
    private readonly StreamFeedback[] _feedback = new StreamFeedback[256];
    private readonly byte[] _statusDatagram = new byte[MediaPacket.HeaderLength + StreamStatus.Length + MediaPacket.TagLength];
    private SocketAddress? _client;
    private long _lastClientPacket;
    private volatile bool _stopping;

    /// <param name="socket">The host's media socket; it outlives the channel.</param>
    public HostMediaChannel(MediaSocket socket, byte[] hostToClientKey, byte[] clientToHostKey, IHostMediaEvents events)
    {
        _socket = socket;
        _hostToClientKey = hostToClientKey;
        _receiveCipher = new PacketCipher(clientToHostKey);
        _statusCipher = new PacketCipher(hostToClientKey);
        _events = events;
        Array.Fill(_lastSequence, -1);
        _thread = new Thread(ReceiveLoop) { Name = "Media receive", IsBackground = true };
    }

    public SocketAddress? ClientAddress => Volatile.Read(ref _client);

    /// <summary><see cref="Stopwatch"/> time of the client's latest authentic datagram, or 0.</summary>
    public long LastClientPacket => Volatile.Read(ref _lastClientPacket);

    public void Start() => _thread.Start();

    /// <summary>A packetizer for one stream; it runs on the caller's thread with its own cipher.</summary>
    /// <param name="frameCapacity">The largest frame expected, such as a key frame that fills the encoder's VBV.</param>
    public VideoPacketizer CreateStream(byte stream, int maxDatagram, int fecPercent, int frameCapacity, out PacketCipher cipher)
    {
        cipher = new PacketCipher(_hostToClientKey);
        return new VideoPacketizer(stream, cipher, this, maxDatagram, fecPercent, frameCapacity);
    }

    /// <summary>Sends to the client's address once known; any thread.</summary>
    public void Send(ReadOnlySpan<byte> datagram)
    {
        if (ClientAddress is { } client)
            _socket.Send(datagram, client);
    }

    /// <summary>Tells the client the newest frame sent on a stream. Call from one thread.</summary>
    public void SendStatus(byte stream, long newestFrame)
    {
        var datagram = _statusDatagram.AsSpan();
        MediaPacket.WriteHeader(datagram, PacketType.StreamStatus, stream, _statusSequence[stream]++);
        new StreamStatus(newestFrame).Write(datagram[MediaPacket.HeaderLength..]);
        Send(datagram[.._statusCipher.Seal(datagram, MediaPacket.HeaderLength, StreamStatus.Length)]);
    }

    private void ReceiveLoop()
    {
        using var mmcss = MmcssScope.Enter("Capture");
        var buffer = new byte[2048];
        var from = MediaSocket.NewAddress();
        while (!_stopping)
        {
            var length = _socket.Receive(buffer, from, ReceiveTimeoutMicros);
            if (length == 0 || !MediaPacket.TryReadHeader(buffer.AsSpan(0, length), out var type, out var stream, out var sequence))
                continue;

            var datagram = buffer.AsSpan(0, length);
            var bodyLength = _receiveCipher.Open(datagram, MediaPacket.HeaderLength);
            if (bodyLength < 0 || (long)sequence <= _lastSequence[(byte)type])
                continue;

            _lastSequence[(byte)type] = (long)sequence;
            Volatile.Write(ref _lastClientPacket, Stopwatch.GetTimestamp());
            if (!from.Equals(_client))
            {
                var address = new SocketAddress(from.Family, from.Size);
                from.Buffer.CopyTo(address.Buffer);
                Volatile.Write(ref _client, address);
                _events.OnClientAddress(address);
            }

            var body = datagram.Slice(MediaPacket.HeaderLength, bodyLength);
            switch (type)
            {
                case PacketType.Feedback when FeedbackPacket.TryReadHeader(body, out var interval, out var count) && count <= _feedback.Length:
                    for (var i = 0; i < count; i++)
                        _feedback[i] = StreamFeedback.Read(FeedbackPacket.Stream(body, i));

                    _events.OnFeedback(interval, _feedback.AsSpan(0, count));
                    break;
                case PacketType.Recovery when body.Length >= RecoveryRequest.Length:
                    _events.OnRecovery(stream, RecoveryRequest.Read(body));
                    break;
            }
        }
    }

    public void Dispose()
    {
        _stopping = true;
        if (_thread.IsAlive)
            _thread.Join();

        _receiveCipher.Dispose();
        _statusCipher.Dispose();
    }
}
