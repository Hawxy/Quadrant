using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.StationsAndDesktops;

namespace Quadrant.Interop;

public enum DesktopSwitch
{
    /// <summary>The thread was on the input desktop already.</summary>
    Unchanged,

    /// <summary>The thread moved to the input desktop.</summary>
    Switched,

    /// <summary>The input desktop cannot be opened, as the secure desktop cannot by a process that is not SYSTEM; the thread stays where it is.</summary>
    Denied,
}

/// <summary>
/// Moves one thread onto the desktop that receives input, such as the secure desktop that shows UAC prompts and the
/// lock screen (Winlogon) and back to the user's (Default). Desktop Duplication, SendInput and GetCursorInfo only
/// reach the input desktop from a thread on it. Call <see cref="Follow"/> from one thread only; it fails on a thread
/// that owns windows or hooks. Does not allocate unless the desktop changes.
/// </summary>
public sealed unsafe class InputDesktop : IDisposable
{
    private const int NameCapacity = 64;

    // GENERIC_ALL: reading, writing and switching, as SendInput and Desktop Duplication need.
    private const uint DesktopAccess = 0x10000000;

    private readonly char[] _name = new char[NameCapacity];
    private int _nameLength;
    private HDESK _desktop;
    private HDESK _original;
    private uint _thread;

    /// <summary>The input desktop's name, such as Default or Winlogon, once <see cref="Follow"/> has succeeded.</summary>
    public string Name => new(_name, 0, _nameLength);

    public DesktopSwitch Follow()
    {
        var desktop = PInvoke.OpenInputDesktop(0, false, (DESKTOP_ACCESS_FLAGS)DesktopAccess);
        if (desktop.IsNull)
            return DesktopSwitch.Denied;

        var name = stackalloc char[NameCapacity];
        if (!PInvoke.GetUserObjectInformation(new HANDLE(desktop.Value), USER_OBJECT_INFORMATION_INDEX.UOI_NAME, name, NameCapacity * sizeof(char), null))
        {
            PInvoke.CloseDesktop(desktop);
            return DesktopSwitch.Denied;
        }

        var current = new ReadOnlySpan<char>(name, NameCapacity);
        current = current[..Math.Max(current.IndexOf('\0'), 0)];
        if (!_desktop.IsNull && current.SequenceEqual(_name.AsSpan(0, _nameLength)))
        {
            PInvoke.CloseDesktop(desktop);
            return DesktopSwitch.Unchanged;
        }

        if (_thread == 0)
        {
            _thread = PInvoke.GetCurrentThreadId();
            _original = PInvoke.GetThreadDesktop(_thread);
        }

        if (!PInvoke.SetThreadDesktop(desktop))
        {
            PInvoke.CloseDesktop(desktop);
            return DesktopSwitch.Denied;
        }

        if (!_desktop.IsNull)
            PInvoke.CloseDesktop(_desktop);

        _desktop = desktop;
        current.CopyTo(_name);
        _nameLength = current.Length;
        return DesktopSwitch.Switched;
    }

    /// <summary>
    /// Call from the following thread, which goes back to its original desktop, or once that thread has ended: a
    /// desktop a thread is on cannot be closed.
    /// </summary>
    public void Dispose()
    {
        if (_desktop.IsNull)
            return;

        if (PInvoke.GetCurrentThreadId() == _thread && !_original.IsNull)
            PInvoke.SetThreadDesktop(_original);

        PInvoke.CloseDesktop(_desktop);
        _desktop = default;
    }
}
