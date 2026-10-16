using System.Buffers.Binary;

namespace Quadrant.Codec.Av1;

/// <summary>Writes AV1 temporal units into an IVF container, the simplest format ffmpeg, dav1d and libaom read.</summary>
public sealed class IvfWriter : IDisposable
{
    private const int FileHeaderSize = 32;
    private const int FrameHeaderSize = 12;

    private readonly Stream _stream;
    private readonly byte[] _frameHeader = new byte[FrameHeaderSize];
    private uint _frameCount;

    public IvfWriter(Stream stream, ushort width, ushort height, uint timebaseNumerator, uint timebaseDenominator)
    {
        _stream = stream;
        Span<byte> header = stackalloc byte[FileHeaderSize];
        "DKIF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt16LittleEndian(header[4..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(header[6..], FileHeaderSize);
        "AV01"u8.CopyTo(header[8..]);
        BinaryPrimitives.WriteUInt16LittleEndian(header[12..], width);
        BinaryPrimitives.WriteUInt16LittleEndian(header[14..], height);
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..], timebaseDenominator);
        BinaryPrimitives.WriteUInt32LittleEndian(header[20..], timebaseNumerator);
        _stream.Write(header);
    }

    public void WriteFrame(ReadOnlySpan<byte> temporalUnit, ulong timestamp)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(_frameHeader, (uint)temporalUnit.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(_frameHeader.AsSpan(4), timestamp);
        _stream.Write(_frameHeader);
        _stream.Write(temporalUnit);
        _frameCount++;
    }

    public void Dispose()
    {
        if (_stream.CanSeek)
        {
            Span<byte> count = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(count, _frameCount);
            _stream.Position = 24;
            _stream.Write(count);
        }

        _stream.Dispose();
    }
}
