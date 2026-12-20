using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;

namespace Quadrant.Interop;

/// <summary>Raises how the GPU scheduler treats this process's work against other processes, such as a game.</summary>
public static unsafe partial class GpuScheduling
{
    private const string IncreaseBasePriority = "SeIncreaseBasePriorityPrivilege";
    private const int HighPriorityClass = 4; // D3DKMT_SCHEDULINGPRIORITYCLASS_HIGH
    private const nint CurrentProcess = -1; // The GetCurrentProcess pseudo-handle

    /// <summary>
    /// True when <see cref="RaiseProcessPriority"/> enabled the privilege that lets a device raise its GPU thread
    /// priority above normal; SYSTEM and elevated administrators hold it.
    /// </summary>
    public static bool CanRaiseThreadPriority { get; private set; }

    /// <summary>
    /// Puts this process in the high GPU scheduling class, ahead of normal processes. Realtime is not used: NVIDIA
    /// drivers can freeze encoding or crash with it under hardware-accelerated GPU scheduling. Returns false when the
    /// scheduler refused.
    /// </summary>
    public static bool RaiseProcessPriority()
    {
        CanRaiseThreadPriority = TryEnablePrivilege(IncreaseBasePriority);
        return D3DKMTSetProcessSchedulingPriorityClass(CurrentProcess, HighPriorityClass) == 0;
    }

    /// <summary>Enables a privilege the process token holds; false when it does not hold it.</summary>
    private static bool TryEnablePrivilege(string name)
    {
        HANDLE token;
        if (!PInvoke.OpenProcessToken(PInvoke.GetCurrentProcess(), TOKEN_ACCESS_MASK.TOKEN_ADJUST_PRIVILEGES | TOKEN_ACCESS_MASK.TOKEN_QUERY, &token))
            return false;

        try
        {
            if (!PInvoke.LookupPrivilegeValue(null, name, out var luid))
                return false;

            var privileges = new TOKEN_PRIVILEGES { PrivilegeCount = 1 };
            privileges.Privileges[0] = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = TOKEN_PRIVILEGES_ATTRIBUTES.SE_PRIVILEGE_ENABLED };

            // The call succeeds for a privilege the token lacks and reports ERROR_NOT_ALL_ASSIGNED instead.
            return PInvoke.AdjustTokenPrivileges(token, false, &privileges, 0, null, null) && Marshal.GetLastPInvokeError() == (int)WIN32_ERROR.ERROR_SUCCESS;
        }
        finally
        {
            PInvoke.CloseHandle(token);
        }
    }

    [LibraryImport("gdi32.dll")]
    private static partial int D3DKMTSetProcessSchedulingPriorityClass(nint process, int priorityClass);
}
