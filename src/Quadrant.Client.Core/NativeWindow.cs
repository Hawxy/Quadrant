using System.Runtime.InteropServices;

namespace Quadrant.Client;

/// <summary>Win32 calls CsWin32 cannot generate for an AnyCPU build. Quadrant runs on 64-bit Windows only.</summary>
internal static partial class NativeWindow
{
    public const int GwlStyle = -16;
    public const int GwlpUserData = -21;

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static partial nint SetWindowLongPtr(nint hwnd, int index, nint value);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    public static partial nint GetWindowLongPtr(nint hwnd, int index);
}
