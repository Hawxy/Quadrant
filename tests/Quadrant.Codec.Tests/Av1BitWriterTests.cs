using Quadrant.Codec.Av1;

namespace Quadrant.Codec.Tests;

public class Av1BitWriterTests
{
    [Test]
    public async Task Bits_are_written_most_significant_first()
    {
        var bytes = Write(static (ref Av1BitWriter w) =>
        {
            w.WriteBits(0b101, 3);
            w.WriteBits(0b11111, 5);
            w.WriteBits(0x1, 1);
        });

        await Assert.That(Convert.ToHexString(bytes)).IsEqualTo("BF80");
    }

    [Test]
    [Arguments(0UL, new byte[] { 0x00 })]
    [Arguments(127UL, new byte[] { 0x7F })]
    [Arguments(128UL, new byte[] { 0x80, 0x01 })]
    [Arguments(300UL, new byte[] { 0xAC, 0x02 })]
    public async Task Leb128_matches_reference_encoding(ulong value, byte[] expected)
    {
        var written = Write((ref Av1BitWriter w) => w.WriteLeb128(value));

        await Assert.That(Convert.ToHexString(written)).IsEqualTo(Convert.ToHexString(expected));
        await Assert.That(Av1BitWriter.Leb128Size(value)).IsEqualTo(expected.Length);
    }

    [Test]
    public async Task Signed_values_use_twos_complement()
    {
        var bytes = Write(static (ref Av1BitWriter w) =>
        {
            w.WriteSigned(-1, 7);
            w.WriteBits(0, 1);
            w.WriteSigned(-64, 7);
            w.WriteBits(0, 1);
        });

        await Assert.That(Convert.ToHexString(bytes)).IsEqualTo("FE80");
    }

    [Test]
    [Arguments(0u, "00")]
    [Arguments(2u, "10")]
    [Arguments(3u, "110")]
    [Arguments(4u, "111")]
    public async Task Non_symmetric_values_for_n_5(uint value, string expectedBits)
    {
        var buffer = new byte[4];
        var bitCount = WriteNonSymmetric(buffer, value, 5);

        await Assert.That(Bits(buffer, bitCount)).IsEqualTo(expectedBits);
    }

    [Test]
    public async Task Trailing_bits_set_one_then_pad_with_zeros()
    {
        var bytes = Write(static (ref Av1BitWriter w) =>
        {
            w.WriteBits(0b111, 3);
            w.WriteTrailingBits();
        });

        await Assert.That(Convert.ToHexString(bytes)).IsEqualTo("F0");
    }

    [Test]
    public async Task Temporal_delimiter_is_two_bytes()
    {
        var buffer = new byte[8];
        var length = Av1Obu.WriteTemporalDelimiter(buffer);

        await Assert.That(Convert.ToHexString(buffer.AsSpan(0, length).ToArray())).IsEqualTo("1200");
    }

    [Test]
    public async Task Tile_group_codes_sizes_for_all_but_last_tile()
    {
        byte[] source = [0xAA, 0xAA, 0xFF, 0xBB, 0xBB, 0xBB];
        Av1TileSlice[] tiles = [new(0, 2), new(3, 3)];
        var tileSizeBytes = Av1Obu.TileSizeBytesFor(tiles);
        var buffer = new byte[32];
        var length = Av1Obu.WriteTileGroup(buffer, source, tiles, tileSizeBytes);

        // obu_header, obu_size = 1 prefix + 1 size byte + 2 + 3, prefix, tile_size_minus_1, tiles.
        byte[] expected = [0x22, 0x07, 0x00, 0x01, 0xAA, 0xAA, 0xBB, 0xBB, 0xBB];
        await Assert.That(tileSizeBytes).IsEqualTo((byte)1);
        await Assert.That(Convert.ToHexString(buffer.AsSpan(0, length))).IsEqualTo(Convert.ToHexString(expected));
    }

    private delegate void WriteAction(ref Av1BitWriter writer);

    private static byte[] Write(WriteAction action)
    {
        var buffer = new byte[64];
        var w = new Av1BitWriter(buffer);
        action(ref w);
        return w.Written.ToArray();
    }

    private static int WriteNonSymmetric(byte[] buffer, uint value, uint n)
    {
        var w = new Av1BitWriter(buffer);
        w.WriteNonSymmetric(value, n);
        return w.BitPosition;
    }

    private static string Bits(byte[] buffer, int count)
    {
        var chars = new char[count];
        for (var i = 0; i < count; i++)
            chars[i] = (buffer[i >> 3] & (0x80 >> (i & 7))) != 0 ? '1' : '0';

        return new string(chars);
    }
}
