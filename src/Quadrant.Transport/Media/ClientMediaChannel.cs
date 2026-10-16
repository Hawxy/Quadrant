using System.Diagnostics;
using System.Net;
using Quadrant.Interop;
using Quadrant.Protocol;

namespace Quadrant.Transport.Media;

/// <summary>
/// The client's side of one session's media: one receive thread that decrypts the host's datagrams, feeds each
/// stream's <see cref="VideoReassembler"/>, polls them for losses, and sends hello, feedback and recovery datagrams.
/// Hello goes out every 50 ms until the first datagram arrives, then every second, which keeps the host's view of
/// the client address (and any NAT mapping) alive. <see cref="Input"/> sends the keyboard and mouse.
/// </summary>
public sealed class ClientMediaChannel : IDisposable, IRecoveryRequester
{
    private const int ReceiveTimeoutMicros = 1000;
    private static readonly long PollInterval = Stopwatch.Frequency / 1000;
    private static readonly long FeedbackInterval = Stopwatch.Frequency / 20;

    private readonly MediaSocket _socket = new();
    private readonly SocketAddress _host;
    private readonly PacketCipher _receiveCipher;
    private readonly PacketCipher _sendCipher;
    private readonly VideoReassembler?[] _streams = new VideoReassembler?[256];
    private readonly ulong[] _sequence = new ulong[256];
    private readonly byte[] _sendBuffer = new byte[MediaPacket.HeaderLength + FeedbackPacket.HeaderLength + (256 * StreamFeedback.Length) + MediaPacket.TagLength];
    private readonly Thread _thread;
    private readonly Random _drop = new(1);
    private volatile bool _stopping;
    private long _lastFeedback;
    private long _lastPoll;
    private long _lastHello;
    private long _received;
    private long _dropped;
    private double _dropRate;

    public ClientMediaChannel(IPAddress host, int port, byte[] hostToClientKey, byte[] clientToHostKey)
    {
        _host = MediaSocket.AddressOf(host, port);
        _receiveCipher = new PacketCipher(hostToClientKey);
        _sendCipher = new PacketCipher(clientToHostKey);
        Input = new InputSender(_socket, _host, clientToHostKey);
        _thread = new Thread(ReceiveLoop) { Name = "Media receive", IsBackground = true };
    }

    /// <summary>Fraction of incoming datagrams to discard before decryption, to test loss handling.</summary>
    public double DropRate
    {
        get => Volatile.Read(ref _dropRate);
        set => Volatile.Write(ref _dropRate, value);
    }

    public InputSender Input { get; }

    public long DatagramsReceived => Volatile.Read(ref _received);

    public long DatagramsDropped => Volatile.Read(ref _dropped);

    public void Start() => _thread.Start();

    /// <summary>Starts reassembling a stream; its sink is called on the receive thread.</summary>
    public VideoReassembler AddStream(byte stream, IVideoFrameSink sink)
    {
        var reassembler = new VideoReassembler(stream, sink, this);
        Volatile.Write(ref _streams[stream], reassembler);
        return reassembler;
    }

    public void RemoveStream(byte stream) => Volatile.Write(ref _streams[stream], null);

    /// <summary>The reassembler of a stream being received, for its statistics.</summary>
    public VideoReassembler? Reassembler(byte stream) => Volatile.Read(ref _streams[stream]);

    void IRecoveryRequester.RequestRecovery(byte stream, in RecoveryRequest request)
    {
        var datagram = _sendBuffer.AsSpan();
        MediaPacket.WriteHeader(datagram, PacketType.Recovery, stream, _sequence[(byte)PacketType.Recovery]++);
        request.Write(datagram[MediaPacket.HeaderLength..]);
        _socket.Send(datagram[.._sendCipher.Seal(datagram, MediaPacket.HeaderLength, RecoveryRequest.Length)], _host);
    }

    private void ReceiveLoop()
    {
        using var mmcss = MmcssScope.Enter("Capture");
        var buffer = new byte[2048];
        var from = MediaSocket.NewAddress();
        while (!_stopping)
        {
            var now = Stopwatch.GetTimestamp();
            var helloInterval = Volatile.Read(ref _received) == 0 ? FeedbackInterval : Stopwatch.Frequency;
            if (now - _lastHello >= helloInterval)
                SendHello(now);

            var length = _socket.Receive(buffer, from, ReceiveTimeoutMicros);
            now = Stopwatch.GetTimestamp();
            if (length > 0)
                Dispatch(buffer.AsSpan(0, length), now);

            if (now - _lastPoll >= PollInterval)
            {
                _lastPoll = now;
                for (var i = 0; i < _streams.Length; i++)
                    Volatile.Read(ref _streams[i])?.Poll(now);

                Input.Tick(now);
            }

            if (now - _lastFeedback >= FeedbackInterval)
                SendFeedback(now);
        }
    }

    private void Dispatch(Span<byte> datagram, long now)
    {
        var rate = DropRate;
        if (rate > 0 && _drop.NextDouble() < rate)
        {
            Volatile.Write(ref _dropped, _dropped + 1);
            return;
        }

        if (!MediaPacket.TryReadHeader(datagram, out var type, out var stream, out var sequence) ||
            Volatile.Read(ref _streams[stream]) is not { } reassembler)
        {
            return;
        }

        var headerLength = type == PacketType.Video ? VideoShardHeader.PayloadOffset : MediaPacket.HeaderLength;
        var bodyLength = _receiveCipher.Open(datagram, headerLength);
        if (bodyLength < 0)
            return;

        Volatile.Write(ref _received, _received + 1);
        var body = datagram.Slice(headerLength, bodyLength);
        switch (type)
        {
            case PacketType.Video:
                reassembler.OnPacket(sequence, VideoShardHeader.Read(datagram[MediaPacket.HeaderLength..]), body, datagram.Length, now);
                break;
            case PacketType.StreamStatus when body.Length >= StreamStatus.Length:
                reassembler.OnStatus(StreamStatus.Read(body));
                break;
        }
    }

    private void SendHello(long now)
    {
        _lastHello = now;
        var datagram = _sendBuffer.AsSpan();
        MediaPacket.WriteHeader(datagram, PacketType.Hello, 0, _sequence[(byte)PacketType.Hello]++);
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(datagram[MediaPacket.HeaderLength..], WireClock.ToMicros(now));
        _socket.Send(datagram[.._sendCipher.Seal(datagram, MediaPacket.HeaderLength, sizeof(long))], _host);
    }

    private void SendFeedback(long now)
    {
        var interval = now - _lastFeedback;
        _lastFeedback = now;
        var datagram = _sendBuffer.AsSpan();
        var body = datagram[MediaPacket.HeaderLength..];
        var count = 0;
        for (var i = 0; i < _streams.Length; i++)
        {
            if (Volatile.Read(ref _streams[i]) is { } reassembler)
                reassembler.TakeFeedback().Write(body.Slice(FeedbackPacket.HeaderLength + (count++ * StreamFeedback.Length)));
        }

        if (count == 0)
            return;

        FeedbackPacket.WriteHeader(body, WireClock.ToMicros(interval), count);
        MediaPacket.WriteHeader(datagram, PacketType.Feedback, 0, _sequence[(byte)PacketType.Feedback]++);
        _socket.Send(datagram[.._sendCipher.Seal(datagram, MediaPacket.HeaderLength, FeedbackPacket.Length(count))], _host);
    }

    public void Dispose()
    {
        _stopping = true;
        if (_thread.IsAlive)
            _thread.Join();

        _socket.Dispose();
        _receiveCipher.Dispose();
        _sendCipher.Dispose();
        Input.Dispose();
    }
}
