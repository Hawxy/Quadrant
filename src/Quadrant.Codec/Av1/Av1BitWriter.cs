namespace Quadrant.Codec.Av1;

/// <summary>MSB-first bit writer for AV1 syntax elements (spec section 4.10) over a caller-owned buffer.</summary>
public ref struct Av1BitWriter
{
    private readonly Span<byte> _buffer;
    private int _bitPosition;

    public Av1BitWriter(Span<byte> buffer)
    {
        _buffer = buffer;
        _buffer.Clear();
    }

    public readonly int BitPosition => _bitPosition;

    public readonly bool IsByteAligned => (_bitPosition & 7) == 0;

    /// <summary>Bytes touched so far, counting a partially written final byte.</summary>
    public readonly int ByteCount => (_bitPosition + 7) >> 3;

    public readonly ReadOnlySpan<byte> Written => _buffer[..ByteCount];

    /// <summary>f(n): writes the low <paramref name="bitCount"/> bits of <paramref name="value"/>, most significant first.</summary>
    public void WriteBits(ulong value, int bitCount)
    {
        for (var i = bitCount - 1; i >= 0; i--)
        {
            if (((value >> i) & 1) != 0)
                _buffer[_bitPosition >> 3] |= (byte)(0x80 >> (_bitPosition & 7));

            _bitPosition++;
        }
    }

    public void WriteBool(bool value) => WriteBits(value ? 1u : 0u, 1);

    /// <summary>su(n): signed value in <paramref name="bitCount"/> bits of two's complement.</summary>
    public void WriteSigned(long value, int bitCount) => WriteBits((ulong)value & ((1UL << bitCount) - 1), bitCount);

    /// <summary>ns(n): non-symmetric unsigned value in the range [0, n).</summary>
    public void WriteNonSymmetric(uint value, uint n)
    {
        var w = BitOperations.Log2(n) + 1;
        var m = (1u << w) - n;
        if (value < m)
        {
            WriteBits(value, w - 1);
            return;
        }

        var extended = value + m;
        WriteBits(extended >> 1, w - 1);
        WriteBits(extended & 1, 1);
    }

    /// <summary>le(n): little-endian unsigned value of <paramref name="byteCount"/> bytes. Must be byte aligned.</summary>
    public void WriteLittleEndian(uint value, int byteCount)
    {
        for (var i = 0; i < byteCount; i++)
            WriteBits((value >> (8 * i)) & 0xFF, 8);
    }

    /// <summary>leb128(): unsigned value in 7-bit groups, least significant group first.</summary>
    public void WriteLeb128(ulong value)
    {
        do
        {
            var group = (byte)(value & 0x7F);
            value >>= 7;
            WriteBits(value != 0 ? group | 0x80u : group, 8);
        }
        while (value != 0);
    }

    /// <summary>trailing_bits(): a one bit followed by zeros up to the next byte boundary.</summary>
    public void WriteTrailingBits()
    {
        WriteBits(1, 1);
        ByteAlign();
    }

    /// <summary>byte_alignment(): zero bits up to the next byte boundary.</summary>
    public void ByteAlign() => _bitPosition = (_bitPosition + 7) & ~7;

    public void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        if (!IsByteAligned)
            throw new InvalidOperationException("Byte copy requires byte alignment.");

        bytes.CopyTo(_buffer[(_bitPosition >> 3)..]);
        _bitPosition += bytes.Length * 8;
    }

    public static int Leb128Size(ulong value)
    {
        var size = 1;
        while ((value >>= 7) != 0)
            size++;

        return size;
    }
}
