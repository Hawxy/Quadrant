using System.ComponentModel;
using System.Diagnostics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;

namespace Quadrant.Interop;

/// <summary>
/// A high-resolution waitable timer for deadlines given as <see cref="Stopwatch"/> timestamps. It fires within a fraction of
/// a millisecond whatever the system timer resolution, where Sleep and millisecond wait timeouts can overshoot by a whole
/// 15.6 ms tick. Waits do not allocate; one thread uses a timer at a time.
/// </summary>
public sealed unsafe class HighResolutionTimer : IDisposable
{
    private const uint Infinite = 0xFFFFFFFF;

    private readonly HANDLE _timer;

    public HighResolutionTimer()
    {
        _timer = PInvoke.CreateWaitableTimerEx((SECURITY_ATTRIBUTES*)null, default, PInvoke.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, (uint)SYNCHRONIZATION_ACCESS_RIGHTS.TIMER_ALL_ACCESS);
        if (_timer.IsNull)
            throw new Win32Exception();
    }

    /// <summary>Blocks until <paramref name="deadline"/>; returns at once if it has passed.</summary>
    public void WaitUntil(long deadline)
    {
        if (Arm(deadline))
            PInvoke.WaitForSingleObject(_timer, Infinite);
    }

    /// <summary>Blocks until <paramref name="deadline"/> or until <paramref name="handle"/> is signaled; true when the handle was signaled.</summary>
    public bool WaitUntil(long deadline, nint handle)
    {
        if (!Arm(deadline))
            return PInvoke.WaitForSingleObject((HANDLE)handle, 0) == WAIT_EVENT.WAIT_OBJECT_0;

        var handles = stackalloc HANDLE[2];
        handles[0] = (HANDLE)handle;
        handles[1] = _timer;
        return PInvoke.WaitForMultipleObjects(2, handles, false, Infinite) == WAIT_EVENT.WAIT_OBJECT_0;
    }

    private bool Arm(long deadline)
    {
        var remaining = deadline - Stopwatch.GetTimestamp();
        if (remaining <= 0)
            return false;

        // A negative due time is relative, in 100 ns units.
        var dueTime = -Math.Max(1, remaining * 10_000_000 / Stopwatch.Frequency);
        if (!PInvoke.SetWaitableTimer(_timer, &dueTime, 0, null, null, false))
            throw new Win32Exception();

        return true;
    }

    public void Dispose() => PInvoke.CloseHandle(_timer);
}
