using System.Buffers.Binary;
using System.Text;

namespace Quadrant.Display;

/// <summary>
/// Builds a one-block EDID 1.4 for an 8-bit RGB DisplayPort monitor with one mode: the timing as its preferred
/// detailed timing, range limits around it, 640x480 at 60 Hz (which DisplayPort sources expect as a fallback), and a
/// name. The identity comes from the monitor being overridden, so Windows still sees the same device.
/// </summary>
public static class EdidBuilder
{
    public const int MaxNameLength = 13;

    // A pixel pitch of about 0.233 mm, as on 34-inch 3440x1440 and 27-inch 2560x1440 monitors, so Windows picks the
    // scaling it would for them.
    private const double PixelPitchMm = 0.233;

    /// <summary>A name as an EDID can hold it: printable ASCII, at most <see cref="MaxNameLength"/> characters; null when nothing is left.</summary>
    public static string? CleanName(string? name)
    {
        var ascii = new string([.. (name ?? "").Where(c => c is >= ' ' and <= '~')]).Trim();
        return ascii.Length == 0 ? null : ascii[..Math.Min(ascii.Length, MaxNameLength)].TrimEnd();
    }

    /// <exception cref="ArgumentException">The clock is above what a detailed timing holds, or the name is not printable ASCII.</exception>
    public static byte[] Build(EdidIdentity identity, string name, DetailedTiming timing)
    {
        if (timing.PixelClockKHz > DetailedTiming.MaxPixelClockKHz)
            throw new ArgumentException($"The pixel clock of {timing.PixelClockKHz / 1000.0:0.00} MHz is above the 655.35 MHz an EDID detailed timing can hold.", nameof(timing));

        if (name.Length is 0 or > MaxNameLength || !name.All(c => c is >= ' ' and <= '~'))
            throw new ArgumentException($"The name must be 1 to {MaxNameLength} printable ASCII characters.", nameof(name));

        var edid = new byte[Edid.BlockLength];
        var block = edid.AsSpan();
        block[1..7].Fill(0xFF);
        identity.Write(block);
        block[18] = 1;
        block[19] = 4;

        // Digital input, 8 bits per colour, DisplayPort.
        block[20] = 0xA5;
        var widthMm = (int)Math.Round(timing.HorizontalActive * PixelPitchMm);
        var heightMm = (int)Math.Round(timing.VerticalActive * PixelPitchMm);
        block[21] = (byte)Math.Clamp((widthMm + 5) / 10, 1, 255);
        block[22] = (byte)Math.Clamp((heightMm + 5) / 10, 1, 255);

        // Gamma 2.2; sRGB is the default colour space and the preferred timing is the native mode.
        block[23] = 120;
        block[24] = 0x06;
        WriteSrgbChromaticity(block[25..35]);

        // Established timings: 640x480 at 60 Hz only. Standard timings: none.
        block[35] = 0x20;
        block[38..54].Fill(0x01);

        WriteTiming(block.Slice(54, 18), timing, widthMm, heightMm);
        WriteLimits(block.Slice(72, 18), timing);
        WriteText(block.Slice(90, 18), 0xFC, name);
        block[111] = 0x10;
        block[127] = Edid.Checksum(block[..127]);
        return edid;
    }

    private static void WriteTiming(Span<byte> d, DetailedTiming t, int widthMm, int heightMm)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(d, checked((ushort)(t.PixelClockKHz / 10)));
        d[2] = (byte)t.HorizontalActive;
        d[3] = (byte)t.HorizontalBlank;
        d[4] = (byte)(((t.HorizontalActive >> 8) << 4) | (t.HorizontalBlank >> 8));
        d[5] = (byte)t.VerticalActive;
        d[6] = (byte)t.VerticalBlank;
        d[7] = (byte)(((t.VerticalActive >> 8) << 4) | (t.VerticalBlank >> 8));
        d[8] = (byte)t.HorizontalFrontPorch;
        d[9] = (byte)t.HorizontalSync;
        d[10] = (byte)(((t.VerticalFrontPorch & 0x0F) << 4) | (t.VerticalSync & 0x0F));
        d[11] = (byte)(((t.HorizontalFrontPorch >> 8) << 6) | ((t.HorizontalSync >> 8) << 4) | ((t.VerticalFrontPorch >> 4) << 2) | (t.VerticalSync >> 4));
        d[12] = (byte)widthMm;
        d[13] = (byte)heightMm;
        d[14] = (byte)(((widthMm >> 8) << 4) | (heightMm >> 8));

        // Non-interlaced, digital separate sync.
        d[17] = (byte)(0x18 | (t.VerticalSyncPositive ? 0x04 : 0) | (t.HorizontalSyncPositive ? 0x02 : 0));
    }

    /// <summary>Wide enough not to exclude the mode: 24 Hz up, 1 kHz up, and the clock rounded up to 10 MHz.</summary>
    private static void WriteLimits(Span<byte> d, DetailedTiming t)
    {
        var maxVertical = Math.Min((int)Math.Ceiling(t.RefreshMilliHertz / 1000.0) + 1, 510);
        var maxHorizontal = Math.Min((int)Math.Ceiling(t.HorizontalKHz) + 1, 510);
        d[3] = 0xFD;
        d[4] = (byte)((maxVertical > 255 ? 0x02 : 0) | (maxHorizontal > 255 ? 0x08 : 0));
        d[5] = 24;
        d[6] = (byte)(maxVertical > 255 ? maxVertical - 255 : maxVertical);
        d[7] = 1;
        d[8] = (byte)(maxHorizontal > 255 ? maxHorizontal - 255 : maxHorizontal);
        d[9] = (byte)Math.Min((t.PixelClockKHz + 9_999) / 10_000, 255);

        // Range limits only, no timing formula.
        d[10] = 0x01;
        d[11] = 0x0A;
        d[12..18].Fill(0x20);
    }

    private static void WriteText(Span<byte> d, byte tag, string text)
    {
        d[3] = tag;
        var field = d[5..];
        field.Fill(0x20);
        Encoding.ASCII.GetBytes(text, field);
        if (text.Length < field.Length)
            field[text.Length] = 0x0A;
    }

    /// <summary>The sRGB primaries and D65 white point, as 10-bit fractions.</summary>
    private static void WriteSrgbChromaticity(Span<byte> c)
    {
        ReadOnlySpan<double> xy = [0.640, 0.330, 0.300, 0.600, 0.150, 0.060, 0.3127, 0.3290];
        Span<int> v = stackalloc int[8];
        for (var i = 0; i < 8; i++)
            v[i] = (int)Math.Round(xy[i] * 1024);

        c[0] = (byte)(((v[0] & 3) << 6) | ((v[1] & 3) << 4) | ((v[2] & 3) << 2) | (v[3] & 3));
        c[1] = (byte)(((v[4] & 3) << 6) | ((v[5] & 3) << 4) | ((v[6] & 3) << 2) | (v[7] & 3));
        for (var i = 0; i < 8; i++)
            c[2 + i] = (byte)(v[i] >> 2);
    }
}
