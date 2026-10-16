using Windows.Win32;
using Windows.Win32.System.Threading;

namespace Quadrant.Interop;

/// <summary>Registers the calling thread with the Multimedia Class Scheduler Service for the lifetime of the scope.</summary>
public sealed class MmcssScope : IDisposable
{
    private readonly AvRevertMmThreadCharacteristicsSafeHandle _handle;

    private MmcssScope(AvRevertMmThreadCharacteristicsSafeHandle handle) => _handle = handle;

    /// <summary>Joins the given MMCSS task (for example "Capture", "Games" or "Pro Audio"); returns null if registration fails.</summary>
    public static MmcssScope? Enter(string task, bool critical = false)
    {
        uint taskIndex = 0;
        var handle = PInvoke.AvSetMmThreadCharacteristics(task, ref taskIndex);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        PInvoke.AvSetMmThreadPriority(handle, critical ? AVRT_PRIORITY.AVRT_PRIORITY_CRITICAL : AVRT_PRIORITY.AVRT_PRIORITY_HIGH);
        return new MmcssScope(handle);
    }

    public void Dispose() => _handle.Dispose();
}
