using Quadrant.Protocol;
using Quadrant.Transport.Congestion;

namespace Quadrant.Transport.Tests;

public class BitrateControllerTests
{
    private const long Interval = 50_000;
    private const long Max = 60_000_000;

    [Test]
    public async Task A_clean_path_stays_at_the_maximum()
    {
        var controller = new BitrateController(Max, 2_000_000, 10);
        var now = 0L;
        for (var i = 0; i < 100; i++)
            controller.OnFeedback(now += Interval, Interval, [Report(queue: 300)]);

        await Assert.That(controller.TargetBps).IsEqualTo(Max);
        await Assert.That(controller.FecPercent).IsEqualTo(10);
    }

    [Test]
    public async Task A_growing_queue_cuts_the_rate_after_two_intervals_then_it_recovers()
    {
        var controller = new BitrateController(Max, 2_000_000, 10);
        var now = 0L;
        await Assert.That(controller.OnFeedback(now += Interval, Interval, [Report(queue: 15_000)])).IsFalse();
        await Assert.That(controller.OnFeedback(now += Interval, Interval, [Report(queue: 15_000)])).IsTrue();
        await Assert.That(controller.TargetBps).IsEqualTo((long)(Max * 0.85));

        // Cuts are spaced, so a congested second only cuts about three times.
        for (var i = 0; i < 18; i++)
            controller.OnFeedback(now += Interval, Interval, [Report(queue: 15_000)]);

        await Assert.That(controller.Decreases).IsEqualTo(4);
        var low = controller.TargetBps;

        for (var i = 0; i < 20; i++)
            controller.OnFeedback(now += Interval, Interval, [Report(queue: 0)]);

        await Assert.That(controller.TargetBps).IsEqualTo(low);
        for (var i = 0; i < 400; i++)
            controller.OnFeedback(now += Interval, Interval, [Report(queue: 0)]);

        await Assert.That(controller.TargetBps).IsEqualTo(Max);
    }

    [Test]
    public async Task Random_loss_below_ten_percent_neither_cuts_the_rate_nor_stops_it_recovering_from_a_queue()
    {
        var controller = new BitrateController(Max, 2_000_000, 10);
        var now = 0L;
        controller.OnFeedback(now += Interval, Interval, [Report(framesLost: 1)]);
        await Assert.That(controller.TargetBps).IsEqualTo(Max);

        // Queue spikes cut the rate again and again while 5% of packets are lost.
        for (var spike = 0; spike < 10; spike++)
        {
            controller.OnFeedback(now += Interval, Interval, [Report(queue: 15_000, received: 950, lost: 50)]);
            controller.OnFeedback(now += Interval, Interval, [Report(queue: 15_000, received: 950, lost: 50)]);
            for (var i = 0; i < 40; i++)
                controller.OnFeedback(now += Interval, Interval, [Report(received: 950, lost: 50, framesLost: 1)]);
        }

        await Assert.That(controller.Decreases).IsEqualTo(10);
        for (var i = 0; i < 400; i++)
            controller.OnFeedback(now += Interval, Interval, [Report(received: 950, lost: 50, framesLost: 1)]);

        await Assert.That(controller.TargetBps).IsEqualTo(Max);
        await Assert.That(controller.FecPercent).IsEqualTo(25);
    }

    [Test]
    public async Task After_heavy_loss_random_loss_holds_the_rate_where_it_was_cut()
    {
        var controller = new BitrateController(Max, 2_000_000, 10);
        var now = 0L;
        while (controller.Loss <= 0.10)
            controller.OnFeedback(now += Interval, Interval, [Report(received: 800, lost: 200)]);

        while (controller.Loss > 0.05)
            controller.OnFeedback(now += Interval, Interval, [Report(received: 970, lost: 30)]);

        var cut = controller.TargetBps;
        for (var i = 0; i < 400; i++)
            controller.OnFeedback(now += Interval, Interval, [Report(received: 970, lost: 30)]);

        await Assert.That(cut).IsLessThan(Max);
        await Assert.That(controller.TargetBps).IsEqualTo(cut);

        for (var i = 0; i < 400; i++)
            controller.OnFeedback(now += Interval, Interval, [Report()]);

        await Assert.That(controller.TargetBps).IsEqualTo(Max);
    }

    [Test]
    public async Task Parity_follows_packet_loss_and_the_rate_never_drops_below_the_minimum()
    {
        var controller = new BitrateController(Max, 20_000_000, 10);
        var now = 0L;
        for (var i = 0; i < 100; i++)
            controller.OnFeedback(now += Interval, Interval, [Report(received: 950, lost: 50)]);

        await Assert.That(controller.Loss).IsEqualTo(0.05).Within(0.001);
        await Assert.That(controller.FecPercent).IsEqualTo(25);
        await Assert.That(controller.TargetBps).IsEqualTo(Max);

        for (var i = 0; i < 200; i++)
            controller.OnFeedback(now += Interval, Interval, [Report(received: 700, lost: 300, framesLost: 1)]);

        await Assert.That(controller.TargetBps).IsEqualTo(20_000_000);
        await Assert.That(controller.FecPercent).IsEqualTo(50);
    }

    [Test]
    public async Task Streams_share_the_rate_by_pixel_rate()
    {
        var big = 3440.0 * 1440 * 280;
        var small = 1440.0 * 2560 * 144;

        await Assert.That(BitrateController.Share(60_000_000, big, big + small) + BitrateController.Share(60_000_000, small, big + small)).IsEqualTo(60_000_000).Within(2);
        await Assert.That(BitrateController.Share(60_000_000, big, big + small)).IsGreaterThan(40_000_000);
    }

    private static StreamFeedback Report(int queue = 0, uint received = 1000, uint lost = 0, uint framesLost = 0) =>
        new(0, received, lost, 100, 0, framesLost, queue, received * 1400);
}
