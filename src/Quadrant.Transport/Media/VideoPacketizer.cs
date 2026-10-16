using System.Runtime.CompilerServices;
using Quadrant.Protocol;
using Quadrant.Transport.Fec;

namespace Quadrant.Transport.Media;

/// <summary>
/// Cuts one stream's frames into encrypted datagrams with Reed-Solomon parity (see <see cref="VideoShardHeader"/>) and
/// sends them in order: each block's data shards, then its parity. Shards are sized so a frame needs the fewest
/// datagrams and pads less than one byte per shard. Runs on the stream's output thread and does not allocate once its
/// buffers have grown to the largest frame.
/// </summary>
public sealed class VideoPacketizer : IDisposable
{
    private readonly byte _stream;
    private readonly PacketCipher _cipher;
    private readonly IDatagramSender _sender;
    private readonly int _maxShard;
    private readonly byte[] _datagram;
    private readonly byte[] _parity;
    private readonly StrongBox<ulong> _sequence;
    private byte[] _payload;
    private int _fecPercent;
    private long _newestFrame = -1;
    private long _bytes;

    /// <param name="cipher">Seals this stream's datagrams; the packetizer owns it.</param>
    /// <param name="maxDatagram">Largest UDP payload to send.</param>
    /// <param name="frameCapacity">Frame size the payload buffer starts at; a larger frame grows it once.</param>
    /// <param name="sequence">The stream id's next datagram number, shared by every packetizer that uses the id, so a reused id never repeats a nonce.</param>
    public VideoPacketizer(
        byte stream, PacketCipher cipher, IDatagramSender sender, int maxDatagram, int fecPercent, int frameCapacity = 256 * 1024, StrongBox<ulong>? sequence = null)
    {
        _sequence = sequence ?? new StrongBox<ulong>();
        _maxShard = maxDatagram - VideoShardHeader.PayloadOffset - MediaPacket.TagLength;
        ArgumentOutOfRangeException.ThrowIfLessThan(_maxShard, 64, nameof(maxDatagram));
        _stream = stream;
        _cipher = cipher;
        _sender = sender;
        _datagram = new byte[maxDatagram];

        // Room for a full block of parity, so raising the FEC level never allocates.
        _parity = new byte[ReedSolomon.MaxShards * _maxShard];
        _payload = new byte[frameCapacity + _maxShard];
        FecPercent = fecPercent;
    }

    /// <summary>Parity shards per block as a percentage of its data shards (at least one per block when above 0). Any thread may set it.</summary>
    public int FecPercent
    {
        get => Volatile.Read(ref _fecPercent);
        set => Volatile.Write(ref _fecPercent, Math.Clamp(value, 0, 100));
    }

    /// <summary>The newest frame sent, or -1.</summary>
    public long NewestFrame => Volatile.Read(ref _newestFrame);

    public long BytesSent => Volatile.Read(ref _bytes);

    /// <summary>The sequence number of the next datagram.</summary>
    internal ulong NextSequence => _sequence.Value;

    public void Send(long frame, in FrameInfo info, ReadOnlySpan<byte> temporalUnit)
    {
        var payloadLength = FrameInfo.Length + temporalUnit.Length;
        var shards = (payloadLength + _maxShard - 1) / _maxShard;
        if (shards > ushort.MaxValue)
            throw new ArgumentException($"A {payloadLength}-byte frame needs more than {ushort.MaxValue} datagrams.", nameof(temporalUnit));

        var shardSize = (payloadLength + shards - 1) / shards;
        var padded = shards * shardSize;
        if (_payload.Length < padded)
            _payload = new byte[padded];

        var payload = _payload.AsSpan(0, padded);
        info.Write(payload);
        temporalUnit.CopyTo(payload[FrameInfo.Length..]);
        payload[payloadLength..].Clear();

        var fec = FecPercent;
        var blocks = BlockCount(shards, fec);
        var first = 0;
        for (var b = 0; b < blocks; b++)
        {
            var dataShards = (shards / blocks) + (b < shards % blocks ? 1 : 0);
            var parityShards = ParityShards(dataShards, fec);
            var data = payload.Slice(first * shardSize, dataShards * shardSize);
            var parity = _parity.AsSpan(0, parityShards * shardSize);
            ReedSolomon.Encode(data, dataShards, parity, parityShards, shardSize);
            for (var i = 0; i < dataShards + parityShards; i++)
            {
                var shard = i < dataShards ? data.Slice(i * shardSize, shardSize) : parity.Slice((i - dataShards) * shardSize, shardSize);
                SendShard(new VideoShardHeader(frame, payloadLength, (ushort)first, (byte)i, (byte)dataShards, (byte)parityShards), shard);
            }

            first += dataShards;
        }

        Volatile.Write(ref _newestFrame, frame);
    }

    /// <summary>Parity shards for a block of <paramref name="dataShards"/>: the percentage rounded up, at least one.</summary>
    private static int ParityShards(int dataShards, int fecPercent) =>
        fecPercent <= 0 ? 0 : Math.Max(1, ((dataShards * fecPercent) + 99) / 100);

    /// <summary>The fewest blocks that keep every block, parity included, within <see cref="ReedSolomon.MaxShards"/>.</summary>
    private static int BlockCount(int shards, int fecPercent)
    {
        for (var blocks = 1; ; blocks++)
        {
            var largest = (shards + blocks - 1) / blocks;
            if (largest + ParityShards(largest, fecPercent) <= ReedSolomon.MaxShards)
                return blocks;
        }
    }

    private void SendShard(in VideoShardHeader header, ReadOnlySpan<byte> shard)
    {
        var datagram = _datagram.AsSpan();
        MediaPacket.WriteHeader(datagram, PacketType.Video, _stream, _sequence.Value++);
        header.Write(datagram[MediaPacket.HeaderLength..]);
        var length = _cipher.Seal(datagram, VideoShardHeader.PayloadOffset, shard);
        _sender.Send(datagram[..length]);
        Volatile.Write(ref _bytes, _bytes + length);
    }

    /// <summary>Call once the stream's sender has stopped.</summary>
    public void Dispose() => _cipher.Dispose();
}
