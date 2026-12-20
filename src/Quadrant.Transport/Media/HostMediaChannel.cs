using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using Quadrant.Interop;
using Quadrant.Protocol;

namespace Quadrant.Transport.Media;

/// <summary>Called on the host's media receive thread.</summary>
public interface IHostMediaEvents
{
    /// <summary>The client's media address became known or changed.</summary>
    void OnClientAddress(SocketAddress address);

    /// <summary>The client's feedback; a stream it lists is ready to receive.</summary>
    void OnFeedback(long intervalMicros, ReadOnlySpan<StreamFeedback> streams);

    void OnRecovery(byte stream, in RecoveryRequest request);

    /// <summary>The body of an <see cref="PacketType.Input"/> datagram, valid during the call.</summary>
    void OnInput(ReadOnlySpan<byte> body);
}

/// <summary>
/// The host's side of one session's media: senders for each stream's datagrams and a receive thread for the
/// client's hello, feedback, recovery and input datagrams. The receive thread also sends each stream's
/// <see cref="StreamStatus"/> every 50 ms. The client's address is learned from its first datagram that
/// authenticates, so it also works behind address translation. Client datagrams must arrive with rising sequence
/// numbers per type, which stops replays.
/// </summary>
public sealed class HostMediaChannel : IDisposable, IDatagramSender
{
    private const int ReceiveTimeoutMicros = 10_000;
    private static readonly long StatusInterval = Stopwatch.Frequency / 20;

    private readonly MediaSocket _socket;
    private readonly byte[] _hostToClientKey;
    private readonly PacketCipher _receiveCipher;
    private readonly PacketCipher _statusCipher;
    private readonly IHostMediaEvents _events;
    private readonly Thread _thread;
    private readonly TaskCompletionSource _clientKnown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly VideoPacketizer?[] _streams = new VideoPacketizer?[256];
    private readonly ulong[] _statusSequence = new ulong[256];
    private readonly StrongBox<ulong>?[] _videoSequence = new StrongBox<ulong>?[256];
    private readonly long[] _lastSequence = new long[256];
    private readonly StreamFeedback[] _feedback = new StreamFeedback[256];
    private readonly byte[] _statusDatagram = new byte[MediaPacket.HeaderLength + StreamStatus.Length + MediaPacket.TagLength];
    private SocketAddress? _client;
    private long _lastClientPacket;
    private long _lastStatus;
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

    /// <summary>Completes when the client's first datagram authenticates.</summary>
    public Task ClientKnown => _clientKnown.Task;

    /// <summary><see cref="Stopwatch"/> time of the client's latest authentic datagram, or 0.</summary>
    public long LastClientPacket => Volatile.Read(ref _lastClientPacket);

    public void Start() => _thread.Start();

    /// <summary>A packetizer for one stream; it runs on the caller's thread with its own cipher. Call from one thread at a time.</summary>
    /// <param name="frameCapacity">The largest frame expected, such as a key frame that fills the encoder's VBV.</param>
    public VideoPacketizer CreateStream(byte stream, int maxDatagram, int fecPercent, int frameCapacity)
    {
        // A stream id comes back after the other 255; its datagram numbers carry on, since the header is the AES-GCM nonce.
        var packetizer = new VideoPacketizer(
            stream, new PacketCipher(_hostToClientKey), this, maxDatagram, fecPercent, frameCapacity, _videoSequence[stream] ??= new StrongBox<ulong>());
        Volatile.Write(ref _streams[stream], packetizer);
        return packetizer;
    }

    /// <summary>Stops sending a stream's status; dispose its packetizer afterwards.</summary>
    public void RemoveStream(byte stream) => Volatile.Write(ref _streams[stream], null);

    /// <summary>Sends to the client's address once known; any thread.</summary>
    public void Send(ReadOnlySpan<byte> datagram)
    {
        if (ClientAddress is { } client)
            _socket.Send(datagram, client);
    }

    /// <summary>Sends equal-sized datagrams to the client's address once known, in one call where the stack can split them; any thread.</summary>
    public void SendBatch(ReadOnlySpan<byte> datagrams, int datagramLength)
    {
        if (ClientAddress is { } client)
            _socket.SendSegmented(datagrams, datagramLength, client);
    }

    private void SendStatus(byte stream, long newestFrame)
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
            var now = Stopwatch.GetTimestamp();
            if (now - _lastStatus >= StatusInterval)
            {
                _lastStatus = now;
                for (var i = 0; i < _streams.Length; i++)
                {
                    if (Volatile.Read(ref _streams[i]) is { } packetizer)
                        SendStatus((byte)i, packetizer.NewestFrame);
                }
            }

            if (length == 0 || !MediaPacket.TryReadHeader(buffer.AsSpan(0, length), out var type, out var stream, out var sequence))
                continue;

            var datagram = buffer.AsSpan(0, length);
            var bodyLength = _receiveCipher.Open(datagram, MediaPacket.HeaderLength);
            if (bodyLength < 0 || (long)sequence <= _lastSequence[(byte)type])
                continue;

            _lastSequence[(byte)type] = (long)sequence;
            Volatile.Write(ref _lastClientPacket, now);
            if (!from.Equals(_client))
            {
                var address = new SocketAddress(from.Family, from.Size);
                from.Buffer.CopyTo(address.Buffer);
                Volatile.Write(ref _client, address);
                _events.OnClientAddress(address);
                _clientKnown.TrySetResult();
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
                case PacketType.Input:
                    _events.OnInput(body);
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
