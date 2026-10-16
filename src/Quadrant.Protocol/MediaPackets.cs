using System.Buffers.Binary;

namespace Quadrant.Protocol;

public enum PacketType : byte
{
    /// <summary>Host to client: one data or parity shard of an encoded frame.</summary>
    Video = 1,

    /// <summary>Host to client: the newest frame sent on a stream, so the client notices a lost frame when nothing follows it.</summary>
    StreamStatus = 2,

    /// <summary>Client to host: announces the client's media address and keeps it alive.</summary>
    Hello = 16,

    /// <summary>Client to host: receive statistics for the bitrate controller.</summary>
    Feedback = 17,

    /// <summary>Client to host: a frame was lost; predict the next frame from the newest good one.</summary>
    Recovery = 18,
}

/// <summary>
/// The 12-byte header every media datagram starts with: type, stream, version, a reserved byte and a 64-bit sequence
/// number. Each sender numbers its own (type, stream) pair from zero under a per-session, per-direction key, so the
/// header is unique and doubles as the AES-GCM nonce. The rest of the datagram is ciphertext followed by the tag.
/// </summary>
public static class MediaPacket
{
    public const byte Version = 1;
    public const int HeaderLength = 12;
    public const int TagLength = 16;
    public const int KeyLength = 32;

    public static void WriteHeader(Span<byte> datagram, PacketType type, byte stream, ulong sequence)
    {
        datagram[0] = (byte)type;
        datagram[1] = stream;
        datagram[2] = Version;
        datagram[3] = 0;
        BinaryPrimitives.WriteUInt64LittleEndian(datagram[4..], sequence);
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> datagram, out PacketType type, out byte stream, out ulong sequence)
    {
        if (datagram.Length < HeaderLength + TagLength || datagram[2] != Version)
        {
            type = default;
            stream = 0;
            sequence = 0;
            return false;
        }

        type = (PacketType)datagram[0];
        stream = datagram[1];
        sequence = BinaryPrimitives.ReadUInt64LittleEndian(datagram[4..]);
        return true;
    }
}

/// <summary>
/// Follows the common header on a <see cref="PacketType.Video"/> datagram (both are authenticated, not encrypted).
/// A frame's payload is a <see cref="FrameInfo"/> followed by the temporal unit, cut into equal data shards. The data
/// shards are grouped into Reed-Solomon blocks of at most 255 shards including parity; a block's data shards are
/// consecutive, starting at <see cref="BlockFirstShard"/>. Shard <c>i</c> of a block is data for i &lt; DataShards and
/// parity after that. Every shard of a frame has the same length, so the last data shard is zero-padded.
/// </summary>
public readonly record struct VideoShardHeader(long Frame, int PayloadLength, ushort BlockFirstShard, byte Shard, byte DataShards, byte ParityShards)
{
    public const int Length = 20;

    /// <summary>Common header plus this one: where the shard bytes start in a datagram.</summary>
    public const int PayloadOffset = MediaPacket.HeaderLength + Length;

    public bool IsParity => Shard >= DataShards;

    public void Write(Span<byte> destination)
    {
        BinaryPrimitives.WriteInt64LittleEndian(destination, Frame);
        BinaryPrimitives.WriteInt32LittleEndian(destination[8..], PayloadLength);
        BinaryPrimitives.WriteUInt16LittleEndian(destination[12..], BlockFirstShard);
        destination[14] = Shard;
        destination[15] = DataShards;
        destination[16] = ParityShards;
        destination[17] = 0;
        destination[18] = 0;
        destination[19] = 0;
    }

    public static VideoShardHeader Read(ReadOnlySpan<byte> source) => new(
        BinaryPrimitives.ReadInt64LittleEndian(source),
        BinaryPrimitives.ReadInt32LittleEndian(source[8..]),
        BinaryPrimitives.ReadUInt16LittleEndian(source[12..]),
        source[14],
        source[15],
        source[16]);
}

/// <summary>Prefixes a frame's temporal unit inside its payload. Times are host-clock microseconds (<see cref="WireClock"/>).</summary>
/// <param name="ReferenceFrame">The frame this one predicts from, or -1 for a key frame.</param>
/// <param name="PresentMicros">When the desktop image was presented on the host.</param>
/// <param name="OutputMicros">When the host finished encoding the frame and started sending it.</param>
public readonly record struct FrameInfo(long ReferenceFrame, long PresentMicros, long OutputMicros, bool IsKeyFrame)
{
    public const int Length = 32;

    public void Write(Span<byte> destination)
    {
        BinaryPrimitives.WriteInt64LittleEndian(destination, ReferenceFrame);
        BinaryPrimitives.WriteInt64LittleEndian(destination[8..], PresentMicros);
        BinaryPrimitives.WriteInt64LittleEndian(destination[16..], OutputMicros);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[24..], IsKeyFrame ? 1u : 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[28..], 0);
    }

    public static FrameInfo Read(ReadOnlySpan<byte> source) => new(
        BinaryPrimitives.ReadInt64LittleEndian(source),
        BinaryPrimitives.ReadInt64LittleEndian(source[8..]),
        BinaryPrimitives.ReadInt64LittleEndian(source[16..]),
        (BinaryPrimitives.ReadUInt32LittleEndian(source[24..]) & 1) != 0);
}

/// <summary>Body of a <see cref="PacketType.StreamStatus"/> datagram.</summary>
/// <param name="NewestFrame">The newest frame the host has sent on the stream, or -1.</param>
public readonly record struct StreamStatus(long NewestFrame)
{
    public const int Length = 8;

    public void Write(Span<byte> destination) => BinaryPrimitives.WriteInt64LittleEndian(destination, NewestFrame);

    public static StreamStatus Read(ReadOnlySpan<byte> source) => new(BinaryPrimitives.ReadInt64LittleEndian(source));
}

/// <summary>Body of a <see cref="PacketType.Recovery"/> datagram.</summary>
/// <param name="LostFrame">The oldest frame the client could not complete.</param>
/// <param name="LastGoodFrame">The newest frame the client decoded with an intact reference chain, or -1 for none.</param>
public readonly record struct RecoveryRequest(long LostFrame, long LastGoodFrame)
{
    public const int Length = 16;

    public void Write(Span<byte> destination)
    {
        BinaryPrimitives.WriteInt64LittleEndian(destination, LostFrame);
        BinaryPrimitives.WriteInt64LittleEndian(destination[8..], LastGoodFrame);
    }

    public static RecoveryRequest Read(ReadOnlySpan<byte> source) =>
        new(BinaryPrimitives.ReadInt64LittleEndian(source), BinaryPrimitives.ReadInt64LittleEndian(source[8..]));
}

/// <summary>One stream's receive statistics over a feedback interval.</summary>
/// <param name="PacketsLost">Packets missing from the sequence, before FEC.</param>
/// <param name="FramesRepaired">Frames completed only with FEC.</param>
/// <param name="FramesLost">Frames neither received nor repaired.</param>
/// <param name="QueueDelayMicros">Largest one-way delay above the minimum seen recently: how much a queue on the path grew.</param>
public readonly record struct StreamFeedback(
    byte Stream,
    uint PacketsReceived,
    uint PacketsLost,
    uint FramesCompleted,
    uint FramesRepaired,
    uint FramesLost,
    int QueueDelayMicros,
    uint Bytes)
{
    public const int Length = 32;

    public void Write(Span<byte> destination)
    {
        destination[0] = Stream;
        destination[1] = destination[2] = destination[3] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], PacketsReceived);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], PacketsLost);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], FramesCompleted);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..], FramesRepaired);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[20..], FramesLost);
        BinaryPrimitives.WriteInt32LittleEndian(destination[24..], QueueDelayMicros);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[28..], Bytes);
    }

    public static StreamFeedback Read(ReadOnlySpan<byte> source) => new(
        source[0],
        BinaryPrimitives.ReadUInt32LittleEndian(source[4..]),
        BinaryPrimitives.ReadUInt32LittleEndian(source[8..]),
        BinaryPrimitives.ReadUInt32LittleEndian(source[12..]),
        BinaryPrimitives.ReadUInt32LittleEndian(source[16..]),
        BinaryPrimitives.ReadUInt32LittleEndian(source[20..]),
        BinaryPrimitives.ReadInt32LittleEndian(source[24..]),
        BinaryPrimitives.ReadUInt32LittleEndian(source[28..]));
}

/// <summary>Body of a <see cref="PacketType.Feedback"/> datagram: the interval length, a count, then one <see cref="StreamFeedback"/> per stream.</summary>
public static class FeedbackPacket
{
    public const int HeaderLength = 12;

    public static int Length(int streams) => HeaderLength + (streams * StreamFeedback.Length);

    public static void WriteHeader(Span<byte> destination, long intervalMicros, int streams)
    {
        BinaryPrimitives.WriteInt64LittleEndian(destination, intervalMicros);
        BinaryPrimitives.WriteInt32LittleEndian(destination[8..], streams);
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> source, out long intervalMicros, out int streams)
    {
        intervalMicros = 0;
        streams = 0;
        if (source.Length < HeaderLength)
            return false;

        intervalMicros = BinaryPrimitives.ReadInt64LittleEndian(source);
        streams = BinaryPrimitives.ReadInt32LittleEndian(source[8..]);
        return streams >= 0 && source.Length >= Length(streams);
    }

    public static ReadOnlySpan<byte> Stream(ReadOnlySpan<byte> body, int index) =>
        body.Slice(HeaderLength + (index * StreamFeedback.Length), StreamFeedback.Length);
}
