using System.Globalization;

namespace Quadrant.Display;

/// <summary>A mode to give a display through an EDID override: its active size and refresh rate.</summary>
public readonly record struct DisplayMode(int Width, int Height, uint RefreshMilliHertz)
{
    public const int MinWidth = 640;
    public const int MaxWidth = 7680;
    public const int MinHeight = 480;
    public const int MaxHeight = 4320;
    public const uint MinRefreshMilliHertz = 24_000;
    public const uint MaxRefreshMilliHertz = 500_000;

    /// <summary>Four-lane HBR2, 8b/10b coded: what every DisplayPort 1.2 sink and dummy plug rated 4K60 carries.</summary>
    public const double Hbr2Gbps = 17.28;

    public double RefreshHz => RefreshMilliHertz / 1000.0;

    /// <summary>The CVT-RB2 timing for this mode.</summary>
    public DetailedTiming Timing() => CvtTiming.ReducedBlankingV2(Width, Height, RefreshHz);

    /// <summary>Why this mode cannot be written, or null when it can.</summary>
    public string? Problem()
    {
        if (Width is < MinWidth or > MaxWidth || Height is < MinHeight or > MaxHeight)
            return $"The size must be {MinWidth} to {MaxWidth} wide and {MinHeight} to {MaxHeight} high.";

        if (RefreshMilliHertz is < MinRefreshMilliHertz or > MaxRefreshMilliHertz)
            return $"The refresh rate must be {MinRefreshMilliHertz / 1000} to {MaxRefreshMilliHertz / 1000} Hz.";

        var timing = Timing();
        return timing.PixelClockKHz > DetailedTiming.MaxPixelClockKHz
            ? $"{this} needs a {timing.PixelClockKHz / 1000.0:0.00} MHz pixel clock, above the 655.35 MHz an EDID detailed timing holds. Lower the refresh rate."
            : null;
    }

    /// <summary>Reads "3440x1440@120" or "1440x2560@143.91".</summary>
    public static bool TryParse(string text, out DisplayMode mode)
    {
        mode = default;
        var at = text.IndexOf('@');
        var x = text.IndexOfAny(['x', 'X']);
        if (x <= 0 || at <= x)
            return false;

        var inv = CultureInfo.InvariantCulture;
        if (!int.TryParse(text.AsSpan(0, x), NumberStyles.None, inv, out var width) ||
            !int.TryParse(text.AsSpan(x + 1, at - x - 1), NumberStyles.None, inv, out var height) ||
            !double.TryParse(text.AsSpan(at + 1), NumberStyles.AllowDecimalPoint, inv, out var hz))
            return false;

        mode = new DisplayMode(width, height, (uint)Math.Round(hz * 1000));
        return true;
    }

    /// <summary>Whether a display running <paramref name="width"/>x<paramref name="height"/> at <paramref name="refreshMilliHertz"/> runs this mode; refresh within 0.5%.</summary>
    public bool IsRunBy(int width, int height, uint refreshMilliHertz) =>
        width == Width && height == Height && Math.Abs((double)refreshMilliHertz - RefreshMilliHertz) <= RefreshMilliHertz * 0.005;

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Width}x{Height}@{RefreshHz:0.###}");
}
