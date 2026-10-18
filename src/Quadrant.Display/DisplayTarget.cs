namespace Quadrant.Display;

/// <summary>How a display is connected, from DisplayConfig's DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY.</summary>
public enum OutputTechnology
{
    Other,
    Vga,
    Dvi,
    Hdmi,
    DisplayPort,

    /// <summary>DisplayPort over USB4 or Thunderbolt tunnelling.</summary>
    DisplayPortUsbTunnel,

    /// <summary>A built-in panel: LVDS, embedded DisplayPort or UDI, or reported as internal.</summary>
    Internal,

    /// <summary>A virtual display driver's monitor, Miracast or another indirect display.</summary>
    Indirect,
}

/// <summary>A monitor connected to a GPU output, as DisplayConfig lists it.</summary>
/// <param name="SourceName">The GDI device name of the desktop it shows, such as \\.\DISPLAY3; empty while it is off.</param>
/// <param name="MonitorName">The name from its EDID, or its connector when it has none.</param>
/// <param name="InstanceId">The monitor's device instance, such as DISPLAY\GSM5B7F\5&amp;1a2b3c&amp;0&amp;UID4352. One per connector.</param>
/// <param name="Active">It shows part of the desktop; the mode and position below are its own only then.</param>
/// <param name="Width">Desktop width, after rotation.</param>
public sealed record DisplayTarget(
    string SourceName,
    string MonitorName,
    string InstanceId,
    OutputTechnology Technology,
    bool Active,
    int Width,
    int Height,
    uint RefreshMilliHertz,
    int Left,
    int Top)
{
    public bool IsPrimary => Active && Left == 0 && Top == 0;

    /// <summary>A monitor plugged into a socket, which may get an EDID override; built-in panels and virtual displays may not.</summary>
    public bool IsExternal =>
        (Technology is OutputTechnology.Vga or OutputTechnology.Dvi or OutputTechnology.Hdmi or OutputTechnology.DisplayPort or OutputTechnology.DisplayPortUsbTunnel) &&
        IsMonitorInstance(InstanceId);

    /// <summary>Whether a device instance id is a monitor's (DISPLAY\...), the only kind with an EDID override.</summary>
    public static bool IsMonitorInstance(string instanceId) => instanceId.StartsWith(@"DISPLAY\", StringComparison.OrdinalIgnoreCase);

    /// <summary>The GDI name without its \\.\ prefix, such as DISPLAY3.</summary>
    public string DisplayName => SourceName.TrimStart('\\', '.');

    public string Connector => Technology switch
    {
        OutputTechnology.DisplayPort => "DisplayPort",
        OutputTechnology.DisplayPortUsbTunnel => "DisplayPort over USB4",
        OutputTechnology.Hdmi => "HDMI",
        OutputTechnology.Dvi => "DVI",
        OutputTechnology.Vga => "VGA",
        OutputTechnology.Internal => "Built-in",
        OutputTechnology.Indirect => "Virtual",
        _ => "Other",
    };

    public string ModeText => Active ? $"{Width}x{Height} at {RefreshMilliHertz / 1000.0:0.##} Hz" : "Off";

    /// <summary>Whether a selection names this target: the end of its GDI name (DISPLAY3) or part of its instance id.</summary>
    public bool Matches(string selection) =>
        (SourceName.Length > 0 && SourceName.EndsWith(selection, StringComparison.OrdinalIgnoreCase)) ||
        InstanceId.Contains(selection, StringComparison.OrdinalIgnoreCase);

    /// <summary>The device instance a monitor interface path belongs to: \\?\DISPLAY#GSM5B7F#5&amp;1a2b&amp;0&amp;UID4352#{guid} is DISPLAY\GSM5B7F\5&amp;1a2b&amp;0&amp;UID4352.</summary>
    public static string InstanceIdOf(string devicePath)
    {
        var path = devicePath.StartsWith(@"\\?\", StringComparison.Ordinal) ? devicePath[4..] : devicePath;
        var guid = path.LastIndexOf("#{", StringComparison.Ordinal);
        if (guid >= 0)
            path = path[..guid];

        return path.Replace('#', '\\');
    }
}
