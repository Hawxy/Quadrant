using Quadrant.Core.Metrics;

namespace Quadrant.Core.Tests;

public class LatencyHistogramTests
{
    private const double RelativeError = 1.0 / 32;

    [Test]
    public async Task Percentiles_follow_recorded_distribution_within_bucket_error()
    {
        var histogram = new LatencyHistogram();
        for (var i = 1; i <= 1000; i++)
            histogram.RecordMicroseconds(i * 10);

        await Assert.That(histogram.Count).IsEqualTo(1000);
        await Assert.That(histogram.PercentileMicroseconds(50)).IsBetween(5000, (long)(5000 * (1 + RelativeError)));
        await Assert.That(histogram.PercentileMicroseconds(99)).IsBetween(9900, (long)(9900 * (1 + RelativeError)));
        await Assert.That(histogram.PercentileMicroseconds(100)).IsEqualTo(10_000);
    }

    [Test]
    public async Task Small_values_are_exact()
    {
        var histogram = new LatencyHistogram();
        for (var us = 0; us < 64; us++)
            histogram.RecordMicroseconds(us);

        await Assert.That(histogram.PercentileMicroseconds(50)).IsEqualTo(31);
    }

    [Test]
    public async Task Overflow_bucket_reports_max()
    {
        var histogram = new LatencyHistogram();
        histogram.RecordMicroseconds(LatencyHistogram.MaxMicroseconds * 2);

        await Assert.That(histogram.PercentileMicroseconds(100)).IsEqualTo(LatencyHistogram.MaxMicroseconds * 2);
    }

    [Test]
    public async Task Recording_does_not_allocate()
    {
        var histogram = new LatencyHistogram();
        histogram.RecordMicroseconds(1);
        var monitor = new GcMonitor();

        for (var i = 0; i < 100_000; i++)
            histogram.RecordMicroseconds(i);

        await Assert.That(monitor.ThreadAllocatedBytes).IsEqualTo(0);
    }
}
