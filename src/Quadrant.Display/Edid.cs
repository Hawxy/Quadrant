using System.Buffers.Binary;
using System.Text;

namespace Quadrant.Display;

/// <summary>
/// The 10 bytes of an EDID's base block that name the monitor (bytes 8 to 17): manufacturer, product code, serial
/// number and date. Windows derives a monitor's device id from them, so an override keeps them.
/// </summary>
public readonly record struct EdidIdentity(ushort Manufacturer, ushort Product, uint Serial, byte Week, byte Year)
{
    /// <summary>For a monitor without an EDID of its own: "QDR", product 1.</summary>
    public static EdidIdentity Default => new(PackManufacturer("QDR"), 1, 0, 0, 2026 - 1990);

    /// <summary>The three-letter PnP id, such as GSM.</summary>
    public string ManufacturerId => new([(char)('@' + ((Manufacturer >> 10) & 31)), (char)('@' + ((Manufacturer >> 5) & 31)), (char)('@' + (Manufacturer & 31))]);

    /// <summary>The PnP id and product code as Windows names the monitor's hardware, such as GSM5B7F.</summary>
    public string HardwareId => $"{ManufacturerId}{Product:X4}";

    public static ushort PackManufacturer(string id)
    {
        if (id.Length != 3 || !id.All(c => c is >= 'A' and <= 'Z'))
            throw new ArgumentException("A PnP id is three capital letters.", nameof(id));

        return (ushort)(((id[0] - '@') << 10) | ((id[1] - '@') << 5) | (id[2] - '@'));
    }

    public static EdidIdentity Read(ReadOnlySpan<byte> block) => new(
        BinaryPrimitives.ReadUInt16BigEndian(block[8..]), BinaryPrimitives.ReadUInt16LittleEndian(block[10..]), BinaryPrimitives.ReadUInt32LittleEndian(block[12..]), block[16], block[17]);

    public void Write(Span<byte> block)
    {
        BinaryPrimitives.WriteUInt16BigEndian(block[8..], Manufacturer);
        BinaryPrimitives.WriteUInt16LittleEndian(block[10..], Product);
        BinaryPrimitives.WriteUInt32LittleEndian(block[12..], Serial);
        block[16] = Week;
        block[17] = Year;
    }
}

/// <summary>The range limits descriptor (0xFD), in whole hertz and kHz.</summary>
public readonly record struct EdidRangeLimits(int MinVerticalHz, int MaxVerticalHz, int MinHorizontalKHz, int MaxHorizontalKHz, int MaxPixelClockMHz);

/// <summary>What an EDID's base block says, as far as Quadrant needs it.</summary>
public sealed record Edid(
    EdidIdentity Identity, byte Version, byte Revision, string? Name, string? SerialText, EdidRangeLimits? RangeLimits, IReadOnlyList<DetailedTiming> Timings, int Extensions)
{
    public const int BlockLength = 128;

    private static ReadOnlySpan<byte> Header => [0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00];

    /// <summary>The first detailed timing, which EDID 1.3 and later make the preferred mode.</summary>
    public DetailedTiming? Preferred => Timings.Count > 0 ? Timings[0] : null;

    /// <summary>Reads the base block; extension blocks after it are counted, not read.</summary>
    /// <exception cref="InvalidDataException">Not an EDID, or its checksum is wrong.</exception>
    public static Edid Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < BlockLength || !data[..8].SequenceEqual(Header))
            throw new InvalidDataException("This is not an EDID: the 8-byte header is missing.");

        var block = data[..BlockLength];
        if (Checksum(block[..127]) != block[127])
            throw new InvalidDataException("The EDID's checksum is wrong.");

        string? name = null;
        string? serial = null;
        EdidRangeLimits? limits = null;
        var timings = new List<DetailedTiming>();
        for (var offset = 54; offset < 126; offset += 18)
        {
            var descriptor = block.Slice(offset, 18);
            if (descriptor[0] != 0 || descriptor[1] != 0)
            {
                timings.Add(ReadTiming(descriptor));
                continue;
            }

            switch (descriptor[3])
            {
                case 0xFC:
                    name = ReadText(descriptor);
                    break;
                case 0xFF:
                    serial = ReadText(descriptor);
                    break;
                case 0xFD:
                    limits = ReadLimits(descriptor);
                    break;
            }
        }

        return new Edid(EdidIdentity.Read(block), block[18], block[19], name, serial, limits, timings, block[126]);
    }

    /// <summary>Reads the base block, or null when it is not a valid EDID.</summary>
    public static Edid? TryParse(ReadOnlySpan<byte> data)
    {
        try
        {
            return Parse(data);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The byte that makes a block's bytes sum to zero.</summary>
    public static byte Checksum(ReadOnlySpan<byte> first127)
    {
        var sum = 0;
        foreach (var b in first127)
            sum += b;

        return (byte)(256 - (sum & 0xFF));
    }

    private static DetailedTiming ReadTiming(ReadOnlySpan<byte> d)
    {
        var flags = d[17];
        return new DetailedTiming(
            BinaryPrimitives.ReadUInt16LittleEndian(d) * 10,
            d[2] | ((d[4] & 0xF0) << 4),
            d[3] | ((d[4] & 0x0F) << 8),
            d[8] | ((d[11] & 0xC0) << 2),
            d[9] | ((d[11] & 0x30) << 4),
            d[5] | ((d[7] & 0xF0) << 4),
            d[6] | ((d[7] & 0x0F) << 8),
            (d[10] >> 4) | ((d[11] & 0x0C) << 2),
            (d[10] & 0x0F) | ((d[11] & 0x03) << 4),
            HorizontalSyncPositive: (flags & 0x02) != 0,
            VerticalSyncPositive: (flags & 0x04) != 0);
    }

    private static string ReadText(ReadOnlySpan<byte> descriptor)
    {
        var text = descriptor[5..];
        var end = text.IndexOf((byte)0x0A);
        return Encoding.ASCII.GetString(end < 0 ? text : text[..end]).TrimEnd();
    }

    /// <summary>Byte 4's flags add 255 to a maximum (bits 1 and 3) or a minimum (bits 0 and 2) above 255.</summary>
    private static EdidRangeLimits ReadLimits(ReadOnlySpan<byte> d)
    {
        var flags = d[4];
        return new EdidRangeLimits(
            d[5] + ((flags & 0x03) == 0x03 ? 255 : 0),
            d[6] + ((flags & 0x02) != 0 ? 255 : 0),
            d[7] + ((flags & 0x0C) == 0x0C ? 255 : 0),
            d[8] + ((flags & 0x08) != 0 ? 255 : 0),
            d[9] * 10);
    }
}
