using System.Diagnostics;

namespace Quadrant.Interop.Tests;

public class HighResolutionTimerTests
{
    private static long Milliseconds(double ms) => (long)(ms * Stopwatch.Frequency / 1000);

    [Test]
    public async Task Waits_until_the_deadline()
    {
        using var timer = new HighResolutionTimer();
        var deadline = Stopwatch.GetTimestamp() + Milliseconds(3);
        timer.WaitUntil(deadline);
        var woke = Stopwatch.GetTimestamp();

        await Assert.That(woke).IsGreaterThanOrEqualTo(deadline);
        await Assert.That(woke - deadline).IsLessThan(Milliseconds(10));
    }

    [Test]
    public async Task Returns_at_once_for_a_passed_deadline()
    {
        using var timer = new HighResolutionTimer();
        var start = Stopwatch.GetTimestamp();
        timer.WaitUntil(start - Milliseconds(1));

        await Assert.That(Stopwatch.GetTimestamp() - start).IsLessThan(Milliseconds(1));
    }

    [Test]
    public async Task Wakes_when_the_handle_is_signaled_before_the_deadline()
    {
        using var timer = new HighResolutionTimer();
        using var signal = new AutoResetEvent(false);
        var setter = new Thread(() =>
        {
            Thread.Sleep(5);
            signal.Set();
        });

        var start = Stopwatch.GetTimestamp();
        setter.Start();
        var signaled = timer.WaitUntil(start + Milliseconds(2000), signal.SafeWaitHandle.DangerousGetHandle());
        setter.Join();

        await Assert.That(signaled).IsTrue();
        await Assert.That(Stopwatch.GetTimestamp() - start).IsLessThan(Milliseconds(1000));
    }

    [Test]
    public async Task Reports_the_deadline_when_the_handle_stays_unsignaled()
    {
        using var timer = new HighResolutionTimer();
        using var signal = new AutoResetEvent(false);
        var deadline = Stopwatch.GetTimestamp() + Milliseconds(3);

        await Assert.That(timer.WaitUntil(deadline, signal.SafeWaitHandle.DangerousGetHandle())).IsFalse();
        await Assert.That(Stopwatch.GetTimestamp()).IsGreaterThanOrEqualTo(deadline);
    }

    [Test]
    public async Task Reports_a_signaled_handle_after_the_deadline_passed()
    {
        using var timer = new HighResolutionTimer();
        using var signal = new AutoResetEvent(true);

        await Assert.That(timer.WaitUntil(Stopwatch.GetTimestamp() - 1, signal.SafeWaitHandle.DangerousGetHandle())).IsTrue();
    }
}
