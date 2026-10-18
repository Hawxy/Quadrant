namespace Quadrant.Display;

/// <summary>A display timing as an EDID detailed timing descriptor holds it; blanking includes the porches and sync.</summary>
/// <param name="PixelClockKHz">A multiple of 10, since a descriptor stores the clock in 10 kHz units.</param>
public readonly record struct DetailedTiming(
    int PixelClockKHz,
    int HorizontalActive,
    int HorizontalBlank,
    int HorizontalFrontPorch,
    int HorizontalSync,
    int VerticalActive,
    int VerticalBlank,
    int VerticalFrontPorch,
    int VerticalSync,
    bool HorizontalSyncPositive,
    bool VerticalSyncPositive)
{
    /// <summary>The most a detailed timing descriptor can hold: 65535 units of 10 kHz.</summary>
    public const int MaxPixelClockKHz = 655_350;

    public int HorizontalTotal => HorizontalActive + HorizontalBlank;

    public int VerticalTotal => VerticalActive + VerticalBlank;

    public uint RefreshMilliHertz => (uint)Math.Round(PixelClockKHz * 1_000_000.0 / ((long)HorizontalTotal * VerticalTotal));

    /// <summary>Line rate in kHz.</summary>
    public double HorizontalKHz => (double)PixelClockKHz / HorizontalTotal;

    /// <summary>The video data rate in Gbps, without link coding.</summary>
    public double DataRateGbps(int bitsPerPixel) => PixelClockKHz * (double)bitsPerPixel / 1_000_000;

    public override string ToString() =>
        $"{HorizontalActive}x{VerticalActive} at {RefreshMilliHertz / 1000.0:0.###} Hz, {HorizontalTotal}x{VerticalTotal} total, {PixelClockKHz / 1000.0:0.00} MHz";
}
