using Quadrant.Core.Metrics;

namespace Quadrant.Core.Tests;

public class LatencyHistogramTests
{
    [Test]
    public async Task Percentiles_follow_recorded_distribution()
    {
        var histogram = new LatencyHistogram();
        for (var us = 1; us <= 1000; us++)
            histogram.RecordMicroseconds(us * 10);

        await Assert.That(histogram.Count).IsEqualTo(1000);
        await Assert.That(histogram.PercentileMicroseconds(50)).IsEqualTo(5010);
        await Assert.That(histogram.PercentileMicroseconds(99)).IsEqualTo(9910);
        await Assert.That(histogram.MaxObservedMicroseconds).IsEqualTo(10_000);
    }

    [Test]
    public async Task Overflow_bucket_reports_max()
    {
        var histogram = new LatencyHistogram();
        histogram.RecordMicroseconds(LatencyHistogram.MaxMicroseconds * 2L);

        await Assert.That(histogram.PercentileMicroseconds(100)).IsEqualTo(LatencyHistogram.MaxMicroseconds * 2L);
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
