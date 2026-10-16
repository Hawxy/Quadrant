using System.Diagnostics;

namespace Quadrant.Protocol;

/// <summary>Microsecond timestamps on the wire, from this machine's <see cref="Stopwatch"/> clock.</summary>
public static class WireClock
{
    public static long Now => ToMicros(Stopwatch.GetTimestamp());

    /// <summary>Converts a <see cref="Stopwatch"/> timestamp without overflowing for long uptimes.</summary>
    public static long ToMicros(long timestamp)
    {
        var frequency = Stopwatch.Frequency;
        return (timestamp / frequency * 1_000_000) + (timestamp % frequency * 1_000_000 / frequency);
    }

    public static long FromMicros(long micros)
    {
        var frequency = Stopwatch.Frequency;
        return (micros / 1_000_000 * frequency) + (micros % 1_000_000 * frequency / 1_000_000);
    }
}
