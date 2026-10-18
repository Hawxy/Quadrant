using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Devices.Display;
using Windows.Win32.Foundation;

namespace Quadrant.Display;

/// <summary>Windows' display configuration (CCD) calls: the paths from GPU sources (desktops) to targets (monitors), and their modes.</summary>
internal static unsafe class DisplayConfig
{
    public const uint PathActive = 0x1;

    public static (DISPLAYCONFIG_PATH_INFO[] Paths, DISPLAYCONFIG_MODE_INFO[] Modes) Query(bool activeOnly)
    {
        var flags = activeOnly ? QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS : QUERY_DISPLAY_CONFIG_FLAGS.QDC_ALL_PATHS;
        while (true)
        {
            Check(PInvoke.GetDisplayConfigBufferSizes(flags, out var pathCount, out var modeCount));
            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            var error = PInvoke.QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes);

            // The configuration changed between the two calls.
            if (error == WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER)
                continue;

            Check(error);
            return (paths[..(int)pathCount], modes[..(int)modeCount]);
        }
    }

    /// <summary>Applies a whole configuration; nothing is saved to Windows' own layout database.</summary>
    public static void Apply(ReadOnlySpan<DISPLAYCONFIG_PATH_INFO> paths, ReadOnlySpan<DISPLAYCONFIG_MODE_INFO> modes) =>
        Check((WIN32_ERROR)PInvoke.SetDisplayConfig(paths, modes, SET_DISPLAY_CONFIG_FLAGS.SDC_APPLY | SET_DISPLAY_CONFIG_FLAGS.SDC_USE_SUPPLIED_DISPLAY_CONFIG | SET_DISPLAY_CONFIG_FLAGS.SDC_ALLOW_CHANGES));

    /// <summary>Applies the layout Windows remembers for the monitors connected now, or extends the desktop over all of them.</summary>
    public static void ApplyRemembered()
    {
        if (PInvoke.SetDisplayConfig(default, default, SET_DISPLAY_CONFIG_FLAGS.SDC_APPLY | SET_DISPLAY_CONFIG_FLAGS.SDC_USE_DATABASE_CURRENT) != 0)
            Check((WIN32_ERROR)PInvoke.SetDisplayConfig(default, default, SET_DISPLAY_CONFIG_FLAGS.SDC_APPLY | SET_DISPLAY_CONFIG_FLAGS.SDC_TOPOLOGY_EXTEND));
    }

    public static string SourceName(LUID adapter, uint sourceId)
    {
        var request = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            header = Header(DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, sizeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME), adapter, sourceId),
        };
        return PInvoke.DisplayConfigGetDeviceInfo(ref request.header) == 0 ? request.viewGdiDeviceName.ToString() : "";
    }

    public static DISPLAYCONFIG_TARGET_DEVICE_NAME? TargetName(LUID adapter, uint targetId)
    {
        var request = new DISPLAYCONFIG_TARGET_DEVICE_NAME
        {
            header = Header(DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME, sizeof(DISPLAYCONFIG_TARGET_DEVICE_NAME), adapter, targetId),
        };
        return PInvoke.DisplayConfigGetDeviceInfo(ref request.header) == 0 ? request : null;
    }

    public static long Luid(LUID luid) => ((long)luid.HighPart << 32) | luid.LowPart;

    public static OutputTechnology Technology(DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY technology) => (uint)technology switch
    {
        0 => OutputTechnology.Vga,
        4 => OutputTechnology.Dvi,
        5 => OutputTechnology.Hdmi,
        10 => OutputTechnology.DisplayPort,
        18 => OutputTechnology.DisplayPortUsbTunnel,
        6 or 11 or 13 or 0x80000000 => OutputTechnology.Internal,
        15 or 16 or 17 => OutputTechnology.Indirect,
        _ => OutputTechnology.Other,
    };

    /// <summary>A path's desktop mode, when it has one.</summary>
    public static DISPLAYCONFIG_SOURCE_MODE? SourceMode(in DISPLAYCONFIG_PATH_INFO path, DISPLAYCONFIG_MODE_INFO[] modes)
    {
        var index = path.sourceInfo.modeInfoIdx;
        return index < modes.Length && modes[index].infoType == DISPLAYCONFIG_MODE_INFO_TYPE.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE ? modes[index].sourceMode : null;
    }

    public static byte[] ToBytes<T>(ReadOnlySpan<T> items) where T : unmanaged => MemoryMarshal.AsBytes(items).ToArray();

    public static T[] FromBytes<T>(byte[] bytes) where T : unmanaged => MemoryMarshal.Cast<byte, T>(bytes).ToArray();

    private static DISPLAYCONFIG_DEVICE_INFO_HEADER Header(DISPLAYCONFIG_DEVICE_INFO_TYPE type, int size, LUID adapter, uint id) =>
        new() { type = type, size = (uint)size, adapterId = adapter, id = id };

    private static void Check(WIN32_ERROR error)
    {
        if (error != WIN32_ERROR.ERROR_SUCCESS)
            throw new Win32Exception((int)error);
    }
}

/// <summary>Lists the monitors connected to every GPU. Needs no administrator.</summary>
public static class DisplayTargets
{
    /// <param name="activeOnly">Only the monitors that show part of the desktop, a much shorter query; otherwise the ones that are off too.</param>
    public static List<DisplayTarget> Enumerate(bool activeOnly = false)
    {
        var (paths, modes) = DisplayConfig.Query(activeOnly);
        var found = new Dictionary<(long, uint), DisplayTarget>();
        foreach (var path in paths)
        {
            var target = path.targetInfo;
            if (!target.targetAvailable)
                continue;

            var key = (DisplayConfig.Luid(target.adapterId), target.id);
            var active = (path.flags & DisplayConfig.PathActive) != 0;
            if (found.TryGetValue(key, out var seen) && (seen.Active || !active))
                continue;

            if (DisplayConfig.TargetName(target.adapterId, target.id) is not { } name)
                continue;

            var devicePath = name.monitorDevicePath.ToString();
            var friendly = name.monitorFriendlyDeviceName.ToString();
            var technology = DisplayConfig.Technology(name.outputTechnology);
            int width = 0, height = 0, left = 0, top = 0;
            uint refresh = 0;
            var sourceName = "";
            if (active)
            {
                sourceName = DisplayConfig.SourceName(path.sourceInfo.adapterId, path.sourceInfo.id);
                if (DisplayConfig.SourceMode(path, modes) is { } source)
                    (width, height, left, top) = ((int)source.width, (int)source.height, source.position.x, source.position.y);

                var rate = target.refreshRate;
                if (rate.Denominator != 0)
                    refresh = (uint)Math.Round(rate.Numerator * 1000.0 / rate.Denominator);
            }

            var display = new DisplayTarget(
                sourceName, friendly, DisplayTarget.InstanceIdOf(devicePath), technology, active, width, height, refresh, left, top);
            found[key] = friendly.Length > 0 ? display : display with { MonitorName = $"{display.Connector} monitor" };
        }

        return [.. found.Values.OrderByDescending(t => t.Active).ThenBy(t => t.Left).ThenBy(t => t.Top)];
    }
}
