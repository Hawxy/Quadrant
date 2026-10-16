using Quadrant.Core.Threading;

namespace Quadrant.Core.Tests;

public class SpscRingTests
{
    [Test]
    public async Task Capacity_rounds_to_power_of_two_and_rejects_when_full()
    {
        var ring = new SpscRing<int>(3);
        await Assert.That(ring.Capacity).IsEqualTo(4);

        for (var i = 0; i < 4; i++)
            await Assert.That(ring.TryEnqueue(i)).IsTrue();

        await Assert.That(ring.TryEnqueue(4)).IsFalse();
        await Assert.That(ring.TryDequeue(out var first)).IsTrue();
        await Assert.That(first).IsEqualTo(0);
    }

    [Test]
    public async Task Preserves_order_across_threads()
    {
        const int total = 1_000_000;
        var ring = new SpscRing<int>(64);
        var producer = new Thread(() =>
        {
            for (var i = 0; i < total; i++)
            {
                while (!ring.TryEnqueue(i))
                    Thread.SpinWait(1);
            }
        });
        producer.Start();

        var expected = 0;
        var outOfOrder = false;
        while (expected < total)
        {
            if (ring.TryDequeue(out var value))
            {
                outOfOrder |= value != expected;
                expected++;
            }
        }

        producer.Join();
        await Assert.That(outOfOrder).IsFalse();
        await Assert.That(ring.Count).IsEqualTo(0);
    }
}
