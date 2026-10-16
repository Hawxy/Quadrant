using System.Diagnostics;

namespace Quadrant.Core.Metrics;

/// <summary>
/// Fixed-bucket latency histogram with 10 µs resolution up to <see cref="MaxMicroseconds"/>.
/// Recording never allocates; it is not thread-safe, so keep one per recording thread.
/// </summary>
public sealed class LatencyHistogram
{
    public const int ResolutionMicroseconds = 10;
    public const int MaxMicroseconds = 250_000;

    private const int BucketCount = MaxMicroseconds / ResolutionMicroseconds;

    private readonly long[] _buckets = new long[BucketCount + 1];
    private long _count;
    private long _sumMicroseconds;
    private long _maxMicroseconds;

    public long Count => _count;

    public double MeanMicroseconds => _count == 0 ? 0 : (double)_sumMicroseconds / _count;

    public long MaxObservedMicroseconds => _maxMicroseconds;

    public void RecordTicks(long stopwatchTicks) =>
        RecordMicroseconds(stopwatchTicks * 1_000_000 / Stopwatch.Frequency);

    public void RecordMicroseconds(long microseconds)
    {
        if (microseconds < 0)
            microseconds = 0;

        var bucket = microseconds / ResolutionMicroseconds;
        _buckets[bucket > BucketCount ? BucketCount : bucket]++;
        _count++;
        _sumMicroseconds += microseconds;
        if (microseconds > _maxMicroseconds)
            _maxMicroseconds = microseconds;
    }

    /// <summary>Returns the upper bound of the bucket containing the given percentile (0-100).</summary>
    public long PercentileMicroseconds(double percentile)
    {
        if (_count == 0)
            return 0;

        var target = (long)Math.Ceiling(_count * Math.Clamp(percentile, 0, 100) / 100.0);
        if (target < 1)
            target = 1;

        long seen = 0;
        for (var i = 0; i < _buckets.Length; i++)
        {
            seen += _buckets[i];
            if (seen >= target)
                return i == BucketCount ? _maxMicroseconds : (i + 1L) * ResolutionMicroseconds;
        }

        return _maxMicroseconds;
    }

    public void Reset()
    {
        Array.Clear(_buckets);
        _count = 0;
        _sumMicroseconds = 0;
        _maxMicroseconds = 0;
    }
}
