using Quadrant.Input;
using Quadrant.Transport.Media;
using Windows.Win32;
using DirectN;

namespace Quadrant.Client.Views;

/// <summary>
/// Sends every key to the host while one of the session's stream windows is in the foreground, including keys
/// Windows would act on itself (Alt+Tab, the Windows key, Alt+F4); other windows get their keys as usual. Ctrl+Alt+Shift
/// with F, M, O or Q, and Ctrl+Alt+End, are local shortcuts for the stream window instead, and while the window's menu
/// is open its keys go to the menu.
/// </summary>
internal sealed unsafe class KeyboardRouter : IKeyboardHandler, IDisposable
{
    private readonly InputSender _input;
    private readonly Lock _lock = new();
    private readonly Dictionary<nint, StreamWindow> _windows = [];
    private readonly KeyboardHook _hook;
    private bool _shift;
    private bool _control;
    private bool _alt;

    public KeyboardRouter(InputSender input)
    {
        _input = input;
        _hook = new KeyboardHook(this);
    }

    public void Add(StreamWindow window)
    {
        lock (_lock)
            _windows[window.Handle] = window;
    }

    public void Remove(StreamWindow window)
    {
        lock (_lock)
            _windows.Remove(window.Handle);
    }

    public bool OnKey(ushort keyCode, bool down, uint virtualKey)
    {
        TrackModifier(virtualKey, down);
        StreamWindow? window;
        lock (_lock)
            _windows.TryGetValue((nint)PInvoke.GetForegroundWindow().Value, out window);

        if (window is null)
            return false;

        // The host never sees a shortcut's key go down, so the input sender drops its release.
        if (down && _control && _alt && ((_shift && virtualKey is 'F' or 'M' or 'O' or 'Q') || virtualKey == (uint)VIRTUAL_KEY.VK_END))
        {
            window.PostHotkey(virtualKey);
            return true;
        }

        if (window.MenuOpen)
        {
            if (down)
                window.PostMenuKey(virtualKey);

            return true;
        }

        _input.Key(keyCode, down);
        return true;
    }

    private void TrackModifier(uint virtualKey, bool down)
    {
        // The hook reports left and right modifiers separately.
        switch ((VIRTUAL_KEY)virtualKey)
        {
            case VIRTUAL_KEY.VK_SHIFT or VIRTUAL_KEY.VK_LSHIFT or VIRTUAL_KEY.VK_RSHIFT:
                _shift = down;
                break;
            case VIRTUAL_KEY.VK_CONTROL or VIRTUAL_KEY.VK_LCONTROL or VIRTUAL_KEY.VK_RCONTROL:
                _control = down;
                break;
            case VIRTUAL_KEY.VK_MENU or VIRTUAL_KEY.VK_LMENU or VIRTUAL_KEY.VK_RMENU:
                _alt = down;
                break;
        }
    }

    public void Dispose() => _hook.Dispose();
}
