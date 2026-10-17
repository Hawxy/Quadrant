using System.Diagnostics;
using Quadrant.Codec.Av1;

namespace Quadrant.Codec.Tests;

public class Av1QpControllerTests
{
    private const long Bitrate = 6_000_000;
    private const double FrameRate = 60;
    private const int BudgetBytes = (int)(Bitrate / FrameRate / 8);

    [Test]
    public async Task Small_frames_lower_the_quantizer_to_its_floor()
    {
        var controller = new Av1QpController(Bitrate, FrameRate);
        var ticks = Stopwatch.GetTimestamp();
        for (var i = 0; i < 60; i++)
            controller.Observe(200, keyFrame: false, controller.Next(keyFrame: false), ticks += Stopwatch.Frequency / 60);

        await Assert.That(controller.Next(keyFrame: false)).IsEqualTo(Av1QpController.MinQp);
    }

    [Test]
    public async Task A_burst_raises_the_quantizer_at_once()
    {
        var controller = new Av1QpController(Bitrate, FrameRate);
        var before = controller.Next(keyFrame: false);
        controller.Observe(BudgetBytes * 4, keyFrame: false, before, Stopwatch.GetTimestamp());

        await Assert.That(controller.Next(keyFrame: false)).IsGreaterThan(before + 32);
    }

    [Test]
    public async Task Frames_that_track_a_size_model_settle_near_the_budget()
    {
        // A frame at quantizer q costs ten budgets at q 16, halving every 48 steps.
        static int Size(uint qp) => (int)(BudgetBytes * 10 * Math.Pow(2, -(qp - 16) / 48.0));

        foreach (var bitrate in new[] { Bitrate, Bitrate / 2 })
        {
            var controller = new Av1QpController(bitrate, FrameRate);
            var ticks = Stopwatch.GetTimestamp();
            var budget = bitrate / FrameRate / 8;
            double total = 0;
            for (var i = 0; i < 240; i++)
            {
                var qp = controller.Next(keyFrame: false);
                var size = Size(qp);
                controller.Observe(size, keyFrame: false, qp, ticks += Stopwatch.Frequency / 60);
                if (i >= 120)
                    total += size;
            }

            await Assert.That(total / 120 / budget).IsBetween(0.8, 1.2);
        }
    }

    [Test]
    public async Task Idle_time_empties_the_bucket()
    {
        var controller = new Av1QpController(Bitrate, FrameRate);
        var ticks = Stopwatch.GetTimestamp();
        controller.Observe(BudgetBytes * 20, keyFrame: false, 100, ticks);

        // A second of nothing drains sixty budgets, so a frame on budget afterwards lowers the quantizer.
        controller.Observe(BudgetBytes, keyFrame: false, 200, ticks + Stopwatch.Frequency);
        await Assert.That(controller.Next(keyFrame: false)).IsLessThanOrEqualTo(200u);
    }
}
