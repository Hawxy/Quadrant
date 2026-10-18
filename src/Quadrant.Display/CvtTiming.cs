namespace Quadrant.Display;

/// <summary>VESA Coordinated Video Timings, version 2 reduced blanking (CVT-RB2), as CRU's "CVT-RB2 standard" computes them.</summary>
public static class CvtTiming
{
    private const int HorizontalBlank = 80;
    private const int HorizontalSync = 32;
    private const int HorizontalFrontPorch = 8;
    private const int VerticalSync = 8;
    private const int VerticalFrontPorch = 1;
    private const int MinVerticalBackPorch = 6;
    private const double MinVerticalBlankMicros = 460;

    /// <summary>The timing for an active size and refresh rate; the clock is rounded to the 10 kHz a descriptor holds.</summary>
    public static DetailedTiming ReducedBlankingV2(int width, int height, double refreshHz)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(refreshHz);

        var linePeriodMicros = (1_000_000 / refreshHz - MinVerticalBlankMicros) / height;
        if (linePeriodMicros <= 0)
            throw new ArgumentOutOfRangeException(nameof(refreshHz), refreshHz, "The refresh rate leaves no time for the active lines.");

        var verticalBlank = Math.Max((int)Math.Floor(MinVerticalBlankMicros / linePeriodMicros) + 1, VerticalFrontPorch + VerticalSync + MinVerticalBackPorch);
        var totalPixels = (long)(width + HorizontalBlank) * (height + verticalBlank);
        var clockKHz = (int)Math.Round(refreshHz * totalPixels / 10_000) * 10;
        return new DetailedTiming(
            clockKHz, width, HorizontalBlank, HorizontalFrontPorch, HorizontalSync, height, verticalBlank, VerticalFrontPorch, VerticalSync,
            HorizontalSyncPositive: true, VerticalSyncPositive: false);
    }
}
