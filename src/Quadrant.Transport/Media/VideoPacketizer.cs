using System.Runtime.CompilerServices;
using Quadrant.Protocol;
using Quadrant.Transport.Fec;

namespace Quadrant.Transport.Media;

/// <summary>
/// Cuts one stream's frames into encrypted datagrams with Reed-Solomon parity (see <see cref="VideoShardHeader"/>) and
/// sends them in order: each block's data shards, then its parity, which is computed only once the data shards are on
/// their way. Shards are sized so a frame needs the fewest datagrams and pads less than one byte per shard, so every
/// datagram of a frame has the same length and they go to the sender in batches. Runs on the stream's output thread
/// and does not allocate once its buffers have grown to the largest frame.
/// </summary>
public sealed class VideoPacketizer : IDisposable
{
    private readonly byte _stream;
    private readonly PacketCipher _cipher;
    private readonly IDatagramSender _sender;
    private readonly int _maxShard;
    private readonly byte[] _batch;
    private readonly byte[] _parity;
    private readonly StrongBox<ulong> _sequence;
    private byte[] _payload;
    private int _fecPercent;
    private long _newestFrame = -1;
    private long _bytes;
    private int _datagramLength;
    private int _batchLength;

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
        _batch = new byte[Math.Max(maxDatagram, MediaSocket.MaxBatchBytes / maxDatagram * maxDatagram)];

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
        _datagramLength = VideoShardHeader.PayloadOffset + shardSize + MediaPacket.TagLength;
        var first = 0;
        for (var b = 0; b < blocks; b++)
        {
            var dataShards = (shards / blocks) + (b < shards % blocks ? 1 : 0);
            var parityShards = ParityShards(dataShards, fec);
            var data = payload.Slice(first * shardSize, dataShards * shardSize);
            for (var i = 0; i < dataShards; i++)
                Queue(new VideoShardHeader(frame, payloadLength, (ushort)first, (byte)i, (byte)dataShards, (byte)parityShards), data.Slice(i * shardSize, shardSize));

            // The data shards do not depend on the parity, so they leave before it is computed.
            Flush();
            if (parityShards > 0)
            {
                var parity = _parity.AsSpan(0, parityShards * shardSize);
                ReedSolomon.Encode(data, dataShards, parity, parityShards, shardSize);
                for (var j = 0; j < parityShards; j++)
                    Queue(new VideoShardHeader(frame, payloadLength, (ushort)first, (byte)(dataShards + j), (byte)dataShards, (byte)parityShards), parity.Slice(j * shardSize, shardSize));
            }

            first += dataShards;
        }

        Flush();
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

    /// <summary>Seals one shard into the next datagram of the batch, sending the batch once another would not fit.</summary>
    private void Queue(in VideoShardHeader header, ReadOnlySpan<byte> shard)
    {
        var datagram = _batch.AsSpan(_batchLength, _datagramLength);
        MediaPacket.WriteHeader(datagram, PacketType.Video, _stream, _sequence.Value++);
        header.Write(datagram[MediaPacket.HeaderLength..]);
        _cipher.Seal(datagram, VideoShardHeader.PayloadOffset, shard);
        _batchLength += _datagramLength;
        if (_batchLength + _datagramLength > _batch.Length)
            Flush();
    }

    private void Flush()
    {
        if (_batchLength == 0)
            return;

        _sender.SendBatch(_batch.AsSpan(0, _batchLength), _datagramLength);
        Volatile.Write(ref _bytes, _bytes + _batchLength);
        _batchLength = 0;
    }

    /// <summary>Call once the stream's sender has stopped.</summary>
    public void Dispose() => _cipher.Dispose();
}
