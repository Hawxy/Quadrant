using System.Runtime.InteropServices;

namespace Quadrant.Client;

internal static partial class Win32
{
    private const uint FlashTray = 0x2;
    private const uint FlashUntilForeground = 0xC;

    /// <summary>Flashes the window's taskbar button until the window comes to the foreground; nothing while it is there.</summary>
    public static void Flash(nint window)
    {
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = window, Flags = FlashTray | FlashUntilForeground };
        FlashWindowEx(in info);
    }

    /// <summary>Physical pixels per effective pixel on the window's monitor.</summary>
    public static double Scale(nint window) => GetDpiForWindow(window) is var dpi and > 0 ? dpi / 96.0 : 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public nint Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FlashWindowEx(in FlashInfo info);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint window);
}
