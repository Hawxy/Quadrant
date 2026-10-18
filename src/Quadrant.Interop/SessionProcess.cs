using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;

namespace Quadrant.Interop;

/// <summary>Finds the interactive session and starts processes in it from a SYSTEM service.</summary>
public static unsafe class SessionProcess
{
    private const uint NoSession = 0xFFFFFFFF;

    /// <summary>The session attached to the physical console, or null while there is none (for example during a session switch).</summary>
    public static uint? ActiveConsoleSession()
    {
        var session = PInvoke.WTSGetActiveConsoleSessionId();
        return session == NoSession ? null : session;
    }

    /// <summary>The session a process runs in, or null if it has exited.</summary>
    public static uint? SessionOf(int processId)
    {
        uint session;
        return PInvoke.ProcessIdToSessionId((uint)processId, &session) ? session : null;
    }

    /// <summary>
    /// Starts <paramref name="path"/> in session <paramref name="sessionId"/> on the interactive desktop (winsta0\default)
    /// with a copy of this process's token moved to that session, and returns a handle to it. Run from a SYSTEM service,
    /// the process runs as SYSTEM in the user's session, so it can later switch to the secure desktop. Moving a token to
    /// another session needs SeTcbPrivilege, which only SYSTEM holds.
    /// </summary>
    public static SafeProcessHandle StartWithOwnToken(uint sessionId, string path, string arguments, string workingDirectory)
    {
        HANDLE token;
        if (!PInvoke.OpenProcessToken(PInvoke.GetCurrentProcess(), TOKEN_ACCESS_MASK.TOKEN_ALL_ACCESS, &token))
            throw new Win32Exception();

        try
        {
            HANDLE primary;
            if (!PInvoke.DuplicateTokenEx(token, TOKEN_ACCESS_MASK.TOKEN_ALL_ACCESS, null, SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation, TOKEN_TYPE.TokenPrimary, &primary))
                throw new Win32Exception();

            try
            {
                var session = sessionId;
                if (!PInvoke.SetTokenInformation(primary, TOKEN_INFORMATION_CLASS.TokenSessionId, &session, sizeof(uint)))
                    throw new Win32Exception();

                var commandLine = $"\"{path}\" {arguments}\0".ToCharArray();
                var startup = new STARTUPINFOW { cb = (uint)sizeof(STARTUPINFOW) };
                PROCESS_INFORMATION process;
                fixed (char* desktop = "winsta0\\default")
                fixed (char* application = path)
                fixed (char* command = commandLine)
                fixed (char* directory = workingDirectory)
                {
                    startup.lpDesktop = desktop;
                    if (!PInvoke.CreateProcessAsUser(primary, application, command, null, null, false, PROCESS_CREATION_FLAGS.CREATE_NO_WINDOW, null, directory, &startup, &process))
                        throw new Win32Exception();
                }

                PInvoke.CloseHandle(process.hThread);
                return new SafeProcessHandle(process.hProcess, ownsHandle: true);
            }
            finally
            {
                PInvoke.CloseHandle(primary);
            }
        }
        finally
        {
            PInvoke.CloseHandle(token);
        }
    }
}
