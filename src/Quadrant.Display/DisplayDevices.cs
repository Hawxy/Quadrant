using Windows.Win32;
using Windows.Win32.Devices.DeviceAndDriverInstallation;
using Windows.Win32.Foundation;

namespace Quadrant.Display;

/// <summary>How to make Windows read a monitor's EDID again after its override changed.</summary>
public enum RestartScope
{
    /// <summary>Nothing now: the override applies at the next replug or reboot.</summary>
    None,

    /// <summary>Disable and enable the monitor's device.</summary>
    Monitor,

    /// <summary>Disable and enable the GPU the monitor hangs off, as CRU's restart tool does. Every screen on it goes dark for a few seconds.</summary>
    Adapter,
}

/// <summary>The displays as the change logic sees them, so tests can stand in for Windows.</summary>
public interface IDisplayDriver
{
    /// <param name="activeOnly">Only the monitors that show part of the desktop.</param>
    IReadOnlyList<DisplayTarget> Targets(bool activeOnly);

    /// <summary>Restarts what <paramref name="scope"/> names for each monitor, each device once. Needs an administrator.</summary>
    void Restart(IReadOnlyCollection<string> instanceIds, RestartScope scope);
}

public sealed class WindowsDisplays : IDisplayDriver
{
    public IReadOnlyList<DisplayTarget> Targets(bool activeOnly) => DisplayTargets.Enumerate(activeOnly);

    public void Restart(IReadOnlyCollection<string> instanceIds, RestartScope scope) => DisplayDevices.Restart(instanceIds, scope);
}

/// <summary>Monitor and GPU device nodes, through the configuration manager.</summary>
public static unsafe class DisplayDevices
{
    // CM_DISABLE_UI_NOT_OK: fail rather than ask the user to reboot.
    private const uint DisableUiNotOk = 0x4;

    public static void Restart(IReadOnlyCollection<string> instanceIds, RestartScope scope)
    {
        if (scope == RestartScope.None)
            return;

        var nodes = new HashSet<uint>();
        foreach (var instanceId in instanceIds)
        {
            var monitor = Locate(instanceId);
            if (scope == RestartScope.Monitor)
            {
                nodes.Add(monitor);
                continue;
            }

            Check(PInvoke.CM_Get_Parent(out var adapter, monitor, 0), $"find the GPU of {instanceId}");
            nodes.Add(adapter);
        }

        foreach (var node in nodes)
        {
            Check(PInvoke.CM_Disable_DevNode(node, DisableUiNotOk), $"disable device {DeviceId(node)}");
            Check(PInvoke.CM_Enable_DevNode(node, 0), $"enable device {DeviceId(node)} again");
        }
    }

    private static uint Locate(string instanceId)
    {
        fixed (char* id = instanceId)
        {
            Check(PInvoke.CM_Locate_DevNode(out var node, new PWSTR(id), CM_LOCATE_DEVNODE_FLAGS.CM_LOCATE_DEVNODE_NORMAL), $"find the monitor {instanceId}");
            return node;
        }
    }

    private static string DeviceId(uint node)
    {
        Span<char> buffer = stackalloc char[400];
        return PInvoke.CM_Get_Device_IDW(node, buffer, 0) == CONFIGRET.CR_SUCCESS ? buffer[..buffer.IndexOf('\0')].ToString() : node.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Check(CONFIGRET result, string action)
    {
        if (result != CONFIGRET.CR_SUCCESS)
            throw new InvalidOperationException($"Could not {action}: configuration manager error {result}.");
    }
}
