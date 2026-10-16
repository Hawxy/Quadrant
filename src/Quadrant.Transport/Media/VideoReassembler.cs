using System.Diagnostics;
using Quadrant.Protocol;
using Quadrant.Transport.Fec;

namespace Quadrant.Transport.Media;

/// <param name="Index">Frame number within the stream.</param>
/// <param name="FirstPacketTimestamp">Local <see cref="Stopwatch"/> time the frame's first datagram arrived.</param>
/// <param name="CompleteTimestamp">Local time the frame became complete.</param>
/// <param name="Repaired">True when FEC rebuilt at least one data shard.</param>
public readonly record struct ReceivedFrame(byte Stream, long Index, FrameInfo Info, long FirstPacketTimestamp, long CompleteTimestamp, int Packets, bool Repaired);

/// <summary>Receives a stream's frames whose reference chain is intact, in order, on the receive thread.</summary>
public interface IVideoFrameSink
{
    /// <summary>The span is only valid during the call.</summary>
    void OnFrame(in ReceivedFrame frame, ReadOnlySpan<byte> temporalUnit);
}

public interface IRecoveryRequester
{
    void RequestRecovery(byte stream, in RecoveryRequest request);
}

/// <summary>
/// Rebuilds one stream's frames from <see cref="VideoPacketizer"/> datagrams. Data shards land directly in the frame
/// buffer; a block missing data shards is repaired once any <c>k</c> of its shards arrived. Frames are delivered in
/// order, and only when their reference chain is intact: a key frame, or a frame whose reference was delivered.
/// A frame is lost when a later frame completes first (the host sends frames in order), or when the host has reported
/// sending it and no datagram has arrived for <see cref="LossTimeout"/>. A loss asks the host, at most once per
/// <see cref="RecoveryRetry"/>, to predict from the newest good frame, until a good frame arrives. Single-threaded;
/// does not allocate once its buffers have grown to the largest frame.
/// </summary>
public sealed class VideoReassembler
{
    private const int SlotCount = 32;
    private const int GoodHistory = 256;
    private static readonly long BaselineWindow = Stopwatch.Frequency * 5;

    private readonly byte _stream;
    private readonly IVideoFrameSink _sink;
    private readonly IRecoveryRequester _recovery;
    private readonly ReedSolomon _fec = new();
    private readonly FrameSlot[] _slots = new FrameSlot[SlotCount];
    private readonly long[] _good = new long[GoodHistory];
    private readonly long _lossTimeout;
    private readonly long _recoveryRetry;
    private long _nextFrame;
    private long _newestSent = -1;
    private long _lastGood = -1;
    private long _lastPacket;
    private long _highestSequence = -1;
    private bool _recoveryPending;
    private long _newestLost = -1;
    private long _lastRequest;
    private long _minDelayCurrent = long.MaxValue;
    private long _minDelayPrevious = long.MaxValue;
    private long _baselineStart;
    private Counters _total;
    private Counters _interval;

    public VideoReassembler(byte stream, IVideoFrameSink sink, IRecoveryRequester recovery, TimeSpan? lossTimeout = null, TimeSpan? recoveryRetry = null)
    {
        _stream = stream;
        _sink = sink;
        _recovery = recovery;
        LossTimeout = lossTimeout ?? TimeSpan.FromMilliseconds(10);
        RecoveryRetry = recoveryRetry ?? TimeSpan.FromMilliseconds(40);
        _lossTimeout = (long)(LossTimeout.TotalSeconds * Stopwatch.Frequency);
        _recoveryRetry = (long)(RecoveryRetry.TotalSeconds * Stopwatch.Frequency);
        for (var i = 0; i < SlotCount; i++)
            _slots[i] = new FrameSlot();

        Array.Fill(_good, -1);
    }

    public byte Stream => _stream;

    public TimeSpan LossTimeout { get; }

    public TimeSpan RecoveryRetry { get; }

    /// <summary>The newest frame delivered to the sink, or -1.</summary>
    public long LastGoodFrame => Volatile.Read(ref _lastGood);

    /// <summary>Totals since the stream started; safe to read from any thread.</summary>
    public Counters Total
    {
        get
        {
            Thread.MemoryBarrier();
            return _total;
        }
    }

    public void OnPacket(ulong sequence, in VideoShardHeader header, ReadOnlySpan<byte> shard, int datagramLength, long timestamp)
    {
        CountSequence(sequence);
        _total.Packets++;
        _interval.Packets++;
        _total.Bytes += datagramLength;
        _interval.Bytes += datagramLength;
        _lastPacket = timestamp;

        var frame = header.Frame;
        if (frame < _nextFrame)
            return;

        if (frame >= _nextFrame + SlotCount)
            Advance(frame - SlotCount + 1, timestamp);

        var slot = _slots[frame % SlotCount];
        if (slot.Frame != frame)
        {
            if (!slot.Begin(frame, header.PayloadLength, shard.Length, timestamp))
                return;
        }
        else if (slot.Complete || slot.PayloadLength != header.PayloadLength || slot.ShardSize != shard.Length)
        {
            return;
        }

        if (slot.FindBlock(header) is not { } block || block.Received[header.Shard])
            return;

        slot.Packets++;
        block.Received[header.Shard] = true;
        block.Count++;
        if (header.Shard < block.DataShards)
        {
            shard.CopyTo(slot.Data.AsSpan((block.First + header.Shard) * slot.ShardSize));
            block.DataCount++;
            slot.DataPresent++;
        }
        else
        {
            shard.CopyTo(block.Parity.AsSpan((header.Shard - block.DataShards) * slot.ShardSize));
        }

        if (block.DataCount < block.DataShards && block.Count >= block.DataShards)
            Repair(slot, block);

        if (slot.DataPresent == slot.DataShards)
        {
            slot.Complete = true;
            slot.CompleteTimestamp = timestamp;
            if (frame > _nextFrame)
                Advance(frame, timestamp);

            DeliverReady(timestamp);
        }
    }

    /// <summary>Records the host's newest sent frame from a <see cref="PacketType.StreamStatus"/> datagram.</summary>
    public void OnStatus(in StreamStatus status) => _newestSent = Math.Max(_newestSent, status.NewestFrame);

    /// <summary>Declares stalled frames lost and repeats an unanswered recovery request; call every millisecond or so.</summary>
    public void Poll(long timestamp)
    {
        if (_newestSent >= _nextFrame && timestamp - _lastPacket >= _lossTimeout)
        {
            Advance(_newestSent + 1, timestamp);
            DeliverReady(timestamp);
        }

        if (_recoveryPending && timestamp - _lastRequest >= _recoveryRetry)
            SendRecovery(timestamp);
    }

    /// <summary>This feedback interval's statistics; starts the next interval.</summary>
    public StreamFeedback TakeFeedback()
    {
        var feedback = new StreamFeedback(
            _stream,
            (uint)_interval.Packets,
            (uint)_interval.PacketsLost,
            (uint)_interval.FramesCompleted,
            (uint)_interval.FramesRepaired,
            (uint)_interval.FramesLost,
            (int)Math.Min(_interval.MaxQueueDelayMicros, int.MaxValue),
            (uint)Math.Min(_interval.Bytes, uint.MaxValue));
        _interval = default;
        return feedback;
    }

    private void Repair(FrameSlot slot, Block block)
    {
        var data = slot.Data.AsSpan(block.First * slot.ShardSize, block.DataShards * slot.ShardSize);
        var parity = block.Parity.AsSpan(0, block.ParityShards * slot.ShardSize);
        if (!_fec.Reconstruct(data, parity, block.DataShards, block.ParityShards, slot.ShardSize, block.Received.AsSpan(0, block.DataShards + block.ParityShards)))
            return;

        slot.DataPresent += block.DataShards - block.DataCount;
        block.DataCount = block.DataShards;
        block.Received.AsSpan(0, block.DataShards).Fill(true);
        slot.Repaired = true;
    }

    /// <summary>Delivers or loses every frame before <paramref name="frame"/>.</summary>
    private void Advance(long frame, long timestamp)
    {
        // A jump far past anything buffered (a host restart, say) counts as one loss rather than one per frame.
        if (frame - _nextFrame > GoodHistory)
        {
            Lose(frame - 1, timestamp);
            _nextFrame = frame;
            return;
        }

        for (; _nextFrame < frame; _nextFrame++)
        {
            var slot = _slots[_nextFrame % SlotCount];
            if (slot.Frame == _nextFrame && slot.Complete)
                Deliver(slot, timestamp);
            else
                Lose(_nextFrame, timestamp);
        }
    }

    private void DeliverReady(long timestamp)
    {
        for (var slot = _slots[_nextFrame % SlotCount]; slot.Frame == _nextFrame && slot.Complete; slot = _slots[_nextFrame % SlotCount])
        {
            Deliver(slot, timestamp);
            _nextFrame++;
        }
    }

    private void Deliver(FrameSlot slot, long timestamp)
    {
        var frame = slot.Frame;
        var info = FrameInfo.Read(slot.Data);
        var good = info.IsKeyFrame || (info.ReferenceFrame >= 0 && _good[info.ReferenceFrame % GoodHistory] == info.ReferenceFrame);
        slot.Frame = -1;
        if (!good)
        {
            _good[frame % GoodHistory] = -1;
            _total.FramesDiscarded++;
            RequestRecovery(frame, timestamp);
            return;
        }

        _good[frame % GoodHistory] = frame;
        Volatile.Write(ref _lastGood, frame);
        _total.FramesCompleted++;
        _interval.FramesCompleted++;
        if (slot.Repaired)
        {
            _total.FramesRepaired++;
            _interval.FramesRepaired++;
        }

        if (_recoveryPending)
        {
            _recoveryPending = false;
            _total.Recoveries++;
        }

        RecordDelay(WireClock.ToMicros(slot.FirstPacketTimestamp) - info.OutputMicros, timestamp);
        _sink.OnFrame(new ReceivedFrame(_stream, frame, info, slot.FirstPacketTimestamp, slot.CompleteTimestamp, slot.Packets, slot.Repaired), slot.Data.AsSpan(FrameInfo.Length, slot.PayloadLength - FrameInfo.Length));
    }

    private void Lose(long frame, long timestamp)
    {
        _good[frame % GoodHistory] = -1;
        var slot = _slots[frame % SlotCount];
        if (slot.Frame == frame)
            slot.Frame = -1;

        _total.FramesLost++;
        _interval.FramesLost++;
        RequestRecovery(frame, timestamp);
    }

    private void RequestRecovery(long frame, long timestamp)
    {
        _newestLost = Math.Max(_newestLost, frame);
        var wasPending = _recoveryPending;
        _recoveryPending = true;
        if (!wasPending || timestamp - _lastRequest >= _recoveryRetry)
            SendRecovery(timestamp);
    }

    private void SendRecovery(long timestamp)
    {
        _lastRequest = timestamp;
        _total.RecoveryRequests++;
        _recovery.RequestRecovery(_stream, new RecoveryRequest(_newestLost, _lastGood));
    }

    /// <summary>
    /// One-way delay includes the clock offset between the machines, so only its rise above the recent minimum
    /// (over the last five to ten seconds) is meaningful: that is the queue building on the path.
    /// </summary>
    private void RecordDelay(long delayMicros, long timestamp)
    {
        if (timestamp - _baselineStart >= BaselineWindow)
        {
            _minDelayPrevious = _minDelayCurrent;
            _minDelayCurrent = long.MaxValue;
            _baselineStart = timestamp;
        }

        _minDelayCurrent = Math.Min(_minDelayCurrent, delayMicros);
        var queue = delayMicros - Math.Min(_minDelayCurrent, _minDelayPrevious);
        _interval.MaxQueueDelayMicros = Math.Max(_interval.MaxQueueDelayMicros, queue);
    }

    private void CountSequence(ulong sequence)
    {
        var s = (long)sequence;
        if (s > _highestSequence)
        {
            if (_highestSequence >= 0)
            {
                _total.PacketsLost += s - _highestSequence - 1;
                _interval.PacketsLost += s - _highestSequence - 1;
            }

            _highestSequence = s;
        }
        else if (_total.PacketsLost > 0)
        {
            // A late datagram was counted as lost when the sequence skipped it.
            _total.PacketsLost--;
            if (_interval.PacketsLost > 0)
                _interval.PacketsLost--;
        }
    }

    /// <summary>Receive statistics; frames are counted when delivered, lost or discarded.</summary>
    /// <param name="FramesDiscarded">Frames that arrived but predict from a frame that was not delivered.</param>
    public record struct Counters(
        long Packets,
        long PacketsLost,
        long Bytes,
        long FramesCompleted,
        long FramesRepaired,
        long FramesLost,
        long FramesDiscarded,
        long RecoveryRequests,
        long Recoveries,
        long MaxQueueDelayMicros);

    private sealed class FrameSlot
    {
        public long Frame = -1;
        public int PayloadLength;
        public int ShardSize;
        public int DataShards;
        public int DataPresent;
        public int Packets;
        public bool Complete;
        public bool Repaired;
        public long FirstPacketTimestamp;
        public long CompleteTimestamp;
        public byte[] Data = new byte[64 * 1024];
        private Block[] _blocks = [new()];
        private int _blockCount;

        public bool Begin(long frame, int payloadLength, int shardSize, long timestamp)
        {
            if (payloadLength < FrameInfo.Length || shardSize == 0)
                return false;

            var shards = (payloadLength + shardSize - 1) / shardSize;
            if (shards > ushort.MaxValue)
                return false;

            if (Data.Length < shards * shardSize)
                Data = new byte[shards * shardSize];

            Frame = frame;
            PayloadLength = payloadLength;
            ShardSize = shardSize;
            DataShards = shards;
            DataPresent = 0;
            Packets = 0;
            Complete = false;
            Repaired = false;
            FirstPacketTimestamp = timestamp;
            CompleteTimestamp = 0;
            _blockCount = 0;
            return true;
        }

        /// <summary>The block a shard belongs to, or null if the header does not fit this frame.</summary>
        public Block? FindBlock(in VideoShardHeader header)
        {
            var dataShards = header.DataShards;
            var parityShards = header.ParityShards;
            if (dataShards == 0 || header.BlockFirstShard + dataShards > DataShards || dataShards + parityShards > ReedSolomon.MaxShards ||
                header.Shard >= dataShards + parityShards)
            {
                return null;
            }

            for (var i = 0; i < _blockCount; i++)
            {
                var existing = _blocks[i];
                if (existing.First == header.BlockFirstShard)
                    return existing.DataShards == dataShards && existing.ParityShards == parityShards ? existing : null;
            }

            if (_blockCount == _blocks.Length)
            {
                Array.Resize(ref _blocks, _blocks.Length * 2);
                for (var i = _blockCount; i < _blocks.Length; i++)
                    _blocks[i] = new Block();
            }

            var block = _blocks[_blockCount++];
            block.Reset(header.BlockFirstShard, dataShards, parityShards, ShardSize);
            return block;
        }
    }

    private sealed class Block
    {
        public int First;
        public int DataShards;
        public int ParityShards;
        public int Count;
        public int DataCount;
        public readonly bool[] Received = new bool[ReedSolomon.MaxShards];
        public byte[] Parity = new byte[16 * 1024];

        public void Reset(int first, int dataShards, int parityShards, int shardSize)
        {
            First = first;
            DataShards = dataShards;
            ParityShards = parityShards;
            Count = 0;
            DataCount = 0;
            Array.Clear(Received);
            if (Parity.Length < parityShards * shardSize)
                Parity = new byte[parityShards * shardSize];
        }
    }
}
