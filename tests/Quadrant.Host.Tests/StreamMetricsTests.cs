using System.Diagnostics;

namespace Quadrant.Host.Tests;

public class StreamMetricsTests
{
    private static long Ms(double milliseconds) => (long)(milliseconds * Stopwatch.Frequency / 1000);

    private static StreamFrame Frame(long index, double presentMs, double outputMs, int length, bool key = false, uint missed = 0) =>
        new(index, key, key ? -1 : index - 1, length, Ms(presentMs), Ms(presentMs + 0.05), Ms(outputMs), Ms(0.02), Ms(outputMs - presentMs - 0.3), Ms(0.01), missed, 0);

    [Test]
    public async Task Summarizes_rates_sizes_and_latency_over_the_recorded_span()
    {
        var metrics = new StreamMetrics();
        for (var i = 0; i < 100; i++)
            metrics.Record(Frame(i, i * 10, (i * 10) + 4, 12_500, key: i == 0, missed: i == 50 ? 2u : 0u));

        var summary = metrics.Summarize();

        await Assert.That(summary.Frames).IsEqualTo(100);
        await Assert.That(summary.KeyFrames).IsEqualTo(1);
        await Assert.That(summary.MissedPresents).IsEqualTo(2);
        await Assert.That(summary.MaxFrameBytes).IsEqualTo(12_500);
        await Assert.That(summary.Seconds).IsEqualTo(0.994).Within(0.001);         // first present at 0 ms, last output at 994 ms
        await Assert.That(summary.FramesPerSecond).IsEqualTo(100 / 0.994).Within(0.01);
        await Assert.That(summary.Mbps).IsEqualTo(100 * 12_500 * 8 / 0.994 / 1e6).Within(0.001);
        await Assert.That(summary.CaptureToOutputP50).IsEqualTo(4000).Within(130);  // the histogram resolves about 3%
    }

    [Test]
    public async Task Reset_starts_a_new_window()
    {
        var metrics = new StreamMetrics();
        metrics.Record(Frame(0, 0, 5, 1000, key: true));
        metrics.Reset();
        metrics.Record(Frame(1, 100, 103, 500));

        var summary = metrics.Summarize(seconds: 1);

        await Assert.That(summary.Frames).IsEqualTo(1);
        await Assert.That(summary.KeyFrames).IsEqualTo(0);
        await Assert.That(summary.FramesPerSecond).IsEqualTo(1);
        await Assert.That(summary.CaptureToOutputP50).IsEqualTo(3000).Within(100);
    }
}
