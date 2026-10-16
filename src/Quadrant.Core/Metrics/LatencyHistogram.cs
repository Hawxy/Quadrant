using System.Diagnostics;

namespace Quadrant.Core.Metrics;

/// <summary>
/// Log-linear latency histogram in microseconds: exact below 64 µs, then 32 buckets per power of two
/// (about 3% relative error) up to <see cref="MaxMicroseconds"/>. Recording never allocates; it is not
/// thread-safe, so keep one per recording thread.
/// </summary>
public sealed class LatencyHistogram
{
    public const long MaxMicroseconds = 1L << 22;

    private const int SubBucketBits = 5;
    private const int SubBucketCount = 1 << SubBucketBits;
    private const int OverflowBucket = SubBucketCount * (22 - SubBucketBits + 1);

    // An instance field: a static one would run a lazy class constructor, which allocates under NativeAOT, on the first record.
    private readonly double _microsecondsPerTick = 1_000_000.0 / Stopwatch.Frequency;
    private readonly long[] _buckets = new long[OverflowBucket + 1];
    private long _count;
    private long _sumMicroseconds;
    private long _maxMicroseconds;

    public long Count => _count;

    public double MeanMicroseconds => _count == 0 ? 0 : (double)_sumMicroseconds / _count;

    public long MaxObservedMicroseconds => _maxMicroseconds;

    public void RecordTicks(long stopwatchTicks) => RecordMicroseconds((long)(stopwatchTicks * _microsecondsPerTick));

    public void RecordMicroseconds(long microseconds)
    {
        microseconds = Math.Max(microseconds, 0);
        _buckets[BucketIndex(microseconds)]++;
        _count++;
        _sumMicroseconds += microseconds;
        _maxMicroseconds = Math.Max(_maxMicroseconds, microseconds);
    }

    /// <summary>Returns the upper bound of the bucket containing the given percentile (0-100), capped at the observed max.</summary>
    public long PercentileMicroseconds(double percentile)
    {
        if (_count == 0)
            return 0;

        var target = Math.Max(1, (long)Math.Ceiling(_count * Math.Clamp(percentile, 0, 100) / 100.0));
        var last = BucketIndex(_maxMicroseconds);
        long seen = 0;
        for (var i = 0; i < last; i++)
        {
            seen += _buckets[i];
            if (seen >= target)
                return Math.Min(BucketUpperBound(i), _maxMicroseconds);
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

    private static int BucketIndex(long microseconds)
    {
        if (microseconds >= MaxMicroseconds)
            return OverflowBucket;

        if (microseconds < SubBucketCount * 2)
            return (int)microseconds;

        var shift = BitOperations.Log2((ulong)microseconds) - SubBucketBits;
        return (SubBucketCount * (shift + 1)) + (int)(microseconds >> shift) - SubBucketCount;
    }

    private static long BucketUpperBound(int index)
    {
        if (index < SubBucketCount * 2)
            return index;

        var shift = (index / SubBucketCount) - 1;
        var mantissa = (index % SubBucketCount) + SubBucketCount;
        return ((mantissa + 1L) << shift) - 1;
    }
}
