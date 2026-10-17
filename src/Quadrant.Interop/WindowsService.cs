using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Services;

namespace Quadrant.Interop;

public enum ServiceState
{
    NotInstalled,
    Stopped,
    Starting,
    Stopping,
    Running,
}

/// <param name="ProcessId">The service's process while it runs; 0 otherwise.</param>
public readonly record struct ServiceInfo(ServiceState State, int ProcessId);

/// <summary>Queries, installs and controls a Windows service through the service control manager.</summary>
public static unsafe class WindowsService
{
    private const uint DeleteAccess = 0x10000;

    /// <summary>The service's state; any user may ask.</summary>
    public static ServiceInfo Query(string name)
    {
        using var manager = OpenManager(PInvoke.SC_MANAGER_CONNECT);
        using var service = TryOpen(manager, name, PInvoke.SERVICE_QUERY_STATUS);
        return service is null ? new ServiceInfo(ServiceState.NotInstalled, 0) : Status(service);
    }

    /// <summary>
    /// Creates the service, or points an existing one at <paramref name="path"/>, to start with Windows as LocalSystem
    /// and restart after a failure. <paramref name="sddl"/> sets who may query, start and stop it. Needs an administrator.
    /// </summary>
    public static void Install(string name, string displayName, string description, string path, string sddl)
    {
        using var manager = OpenManager(PInvoke.SC_MANAGER_CONNECT | PInvoke.SC_MANAGER_CREATE_SERVICE);
        var binaryPath = $"\"{path}\"";
        var existing = TryOpen(manager, name, PInvoke.SERVICE_ALL_ACCESS);
        using var handle = existing ?? PInvoke.CreateService(manager, name, displayName, PInvoke.SERVICE_ALL_ACCESS, ENUM_SERVICE_TYPE.SERVICE_WIN32_OWN_PROCESS, SERVICE_START_TYPE.SERVICE_AUTO_START, SERVICE_ERROR.SERVICE_ERROR_NORMAL, binaryPath, null, null, null, null);
        if (handle.IsInvalid)
            throw new Win32Exception();

        if (existing is not null && !PInvoke.ChangeServiceConfig(handle, ENUM_SERVICE_TYPE.SERVICE_WIN32_OWN_PROCESS, SERVICE_START_TYPE.SERVICE_AUTO_START, SERVICE_ERROR.SERVICE_ERROR_NORMAL, binaryPath, null, null, null, null, displayName))
            throw new Win32Exception();

        fixed (char* text = description)
        {
            var info = new SERVICE_DESCRIPTIONW { lpDescription = text };
            if (!PInvoke.ChangeServiceConfig2W(handle, SERVICE_CONFIG.SERVICE_CONFIG_DESCRIPTION, &info))
                throw new Win32Exception();
        }

        // Restarts 5 s after each of the first two failures and 30 s after later ones; the count resets after a day.
        var actions = stackalloc SC_ACTION[3];
        actions[0] = new SC_ACTION { Type = SC_ACTION_TYPE.SC_ACTION_RESTART, Delay = 5000 };
        actions[1] = new SC_ACTION { Type = SC_ACTION_TYPE.SC_ACTION_RESTART, Delay = 5000 };
        actions[2] = new SC_ACTION { Type = SC_ACTION_TYPE.SC_ACTION_RESTART, Delay = 30000 };
        var failure = new SERVICE_FAILURE_ACTIONSW { dwResetPeriod = 86400, cActions = 3, lpsaActions = actions };
        if (!PInvoke.ChangeServiceConfig2W(handle, SERVICE_CONFIG.SERVICE_CONFIG_FAILURE_ACTIONS, &failure))
            throw new Win32Exception();

        if (!PInvoke.ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, PInvoke.SDDL_REVISION_1, out var descriptor))
            throw new Win32Exception();

        try
        {
            if (!PInvoke.SetServiceObjectSecurity(handle, OBJECT_SECURITY_INFORMATION.DACL_SECURITY_INFORMATION, descriptor))
                throw new Win32Exception();
        }
        finally
        {
            PInvoke.LocalFree((HLOCAL)descriptor.Value);
        }
    }

    /// <summary>Starts the service, if it is not running already, and waits until it runs.</summary>
    public static void Start(string name, TimeSpan timeout)
    {
        using var manager = OpenManager(PInvoke.SC_MANAGER_CONNECT);
        using var service = TryOpen(manager, name, PInvoke.SERVICE_START | PInvoke.SERVICE_QUERY_STATUS) ?? throw new Win32Exception((int)WIN32_ERROR.ERROR_SERVICE_DOES_NOT_EXIST);
        if (!PInvoke.StartService(service, []) && (WIN32_ERROR)Marshal.GetLastPInvokeError() != WIN32_ERROR.ERROR_SERVICE_ALREADY_RUNNING)
            throw new Win32Exception();

        WaitFor(service, ServiceState.Running, timeout);
    }

    /// <summary>Stops the service, if it is installed and running, and waits until it has.</summary>
    public static void Stop(string name, TimeSpan timeout)
    {
        using var manager = OpenManager(PInvoke.SC_MANAGER_CONNECT);
        using var service = TryOpen(manager, name, PInvoke.SERVICE_STOP | PInvoke.SERVICE_QUERY_STATUS);
        if (service is null)
            return;

        if (!PInvoke.ControlService(service, PInvoke.SERVICE_CONTROL_STOP, out _) && (WIN32_ERROR)Marshal.GetLastPInvokeError() != WIN32_ERROR.ERROR_SERVICE_NOT_ACTIVE)
            throw new Win32Exception();

        WaitFor(service, ServiceState.Stopped, timeout);
    }

    /// <summary>Removes the service; Windows deletes it once it has stopped and every handle to it is closed.</summary>
    public static void Delete(string name)
    {
        using var manager = OpenManager(PInvoke.SC_MANAGER_CONNECT);
        using var service = TryOpen(manager, name, DeleteAccess);
        if (service is null)
            return;

        if (!PInvoke.DeleteService(service) && (WIN32_ERROR)Marshal.GetLastPInvokeError() != WIN32_ERROR.ERROR_SERVICE_MARKED_FOR_DELETE)
            throw new Win32Exception();
    }

    private static CloseServiceHandleSafeHandle OpenManager(uint access)
    {
        var manager = PInvoke.OpenSCManager(null, null, access);
        return manager.IsInvalid ? throw new Win32Exception() : manager;
    }

    /// <summary>The service, or null when it is not installed.</summary>
    private static CloseServiceHandleSafeHandle? TryOpen(SafeHandle manager, string name, uint access)
    {
        var service = PInvoke.OpenService(manager, name, access);
        if (!service.IsInvalid)
            return service;

        var error = Marshal.GetLastPInvokeError();
        service.Dispose();
        return (WIN32_ERROR)error == WIN32_ERROR.ERROR_SERVICE_DOES_NOT_EXIST ? null : throw new Win32Exception(error);
    }

    private static ServiceInfo Status(SafeHandle service)
    {
        SERVICE_STATUS_PROCESS status;
        if (!PInvoke.QueryServiceStatusEx(service, SC_STATUS_TYPE.SC_STATUS_PROCESS_INFO, new Span<byte>(&status, sizeof(SERVICE_STATUS_PROCESS)), out _))
            throw new Win32Exception();

        var state = status.dwCurrentState switch
        {
            SERVICE_STATUS_CURRENT_STATE.SERVICE_RUNNING => ServiceState.Running,
            SERVICE_STATUS_CURRENT_STATE.SERVICE_START_PENDING or SERVICE_STATUS_CURRENT_STATE.SERVICE_CONTINUE_PENDING => ServiceState.Starting,
            SERVICE_STATUS_CURRENT_STATE.SERVICE_STOP_PENDING or SERVICE_STATUS_CURRENT_STATE.SERVICE_PAUSE_PENDING => ServiceState.Stopping,
            _ => ServiceState.Stopped,
        };
        return new ServiceInfo(state, state == ServiceState.Stopped ? 0 : (int)status.dwProcessId);
    }

    private static void WaitFor(SafeHandle service, ServiceState wanted, TimeSpan timeout)
    {
        var started = Stopwatch.GetTimestamp();
        while (Status(service).State != wanted)
        {
            if (Stopwatch.GetElapsedTime(started) > timeout)
                throw new TimeoutException($"The service did not reach {wanted} within {timeout.TotalSeconds:F0} s.");

            Thread.Sleep(100);
        }
    }
}

/// <summary>Who is at the other end of a named pipe.</summary>
public static class PipePeer
{
    /// <summary>The session of the process that connected to this server end; null when Windows cannot tell.</summary>
    public static uint? ClientSessionId(SafeHandle pipe)
    {
        return PInvoke.GetNamedPipeClientSessionId(pipe, out var session) ? session : null;
    }

    /// <summary>The process that created the pipe this client end connected to; null when Windows cannot tell.</summary>
    public static int? ServerProcessId(SafeHandle pipe)
    {
        return PInvoke.GetNamedPipeServerProcessId(pipe, out var process) ? (int)process : null;
    }
}
