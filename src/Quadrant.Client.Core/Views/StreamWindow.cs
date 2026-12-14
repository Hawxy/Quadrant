using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Quadrant.Client.Views.Overlay;
using Quadrant.Protocol;
using Quadrant.Transport.Media;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.Input;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Quadrant.Client.Views;

/// <summary>Called on a stream window's thread.</summary>
internal interface IStreamWindowEvents
{
    void OnResized(int width, int height);

    /// <summary>The user closed the window. The owner stops drawing into it, then calls <see cref="StreamWindow.Close"/>.</summary>
    void OnCloseRequested();

    /// <summary>Ctrl+Alt+Shift+Q.</summary>
    void OnDisconnectRequested();

    /// <summary>Ctrl+Alt+End, which stands in for Ctrl+Alt+Del as it does in Remote Desktop.</summary>
    void OnSecureAttentionRequested();

    /// <summary>The window became the active window.</summary>
    void OnActivated();
}

/// <summary>
/// The Win32 window that shows a stream, on its own thread; it can be pointed at a new stream that replaces the old.
/// It forwards the mouse to the host: absolute positions mapped into the stream's picture, or raw relative motion
/// while the mouse is captured. The mouse is captured while the window is active and the host hides its cursor (a
/// game owns the mouse), or the other way round after Ctrl+Alt+Shift+M. The <see cref="StreamOverlay"/> takes the
/// mouse while it is over the overlay's button or its menu is open. Ctrl+Alt+Shift+F toggles full screen and +O the
/// menu. The keyboard reaches the host through <see cref="KeyboardRouter"/>.
/// </summary>
internal sealed unsafe class StreamWindow
{
    private const uint AppCursor = PInvoke.WM_APP + 1;
    private const uint AppHotkey = PInvoke.WM_APP + 2;
    private const uint AppTitle = PInvoke.WM_APP + 3;
    private const uint AppMenuKey = PInvoke.WM_APP + 4;
    private const string ClassName = "QuadrantStream";

    /// <summary>The resource id the .NET SDK gives an exe's ApplicationIcon.</summary>
    private const int AppIconId = 32512;

    private static readonly Lock s_classLock = new();
    private static readonly HCURSOR s_arrow = PInvoke.LoadCursor(HINSTANCE.Null, PInvoke.IDC_ARROW);
    private static int s_classUsers;

    private readonly InputSender _input;
    private readonly IStreamWindowEvents _events;
    private readonly StreamOverlay _overlay;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _created = new();
    private readonly byte[] _rawBuffer = new byte[256];
    private GCHandle _self;
    private HWND _hwnd;
    private string _title;
    private int _clientWidth;
    private int _clientHeight;
    private bool _active;
    private bool _captured;
    private bool _invertCapture;
    private byte _hostButtons;
    private byte _overlayButtons;
    private bool _fullScreen;
    private RECT _windowedRect;
    private WINDOW_STYLE _windowedStyle;
    private readonly CursorCache _cursors;
    private uint _hostCursorId;
    private bool _hostCursorVisible = true;
    private int _mouseX;
    private int _mouseY;
    private float _scale = 1;
    private Exception? _failure;
    private volatile bool _closing;
    private int _stream;
    private int _videoWidth;
    private int _videoHeight;

    public StreamWindow(byte stream, string title, int videoWidth, int videoHeight, InputSender input, IStreamWindowEvents events, StreamOverlay overlay, CursorCache cursors)
    {
        _cursors = cursors;
        _stream = stream;
        _title = title;
        _videoWidth = videoWidth;
        _videoHeight = videoHeight;
        _input = input;
        _events = events;
        _overlay = overlay;
        _overlay.MenuChanged += OnMenuChanged;
        _thread = new Thread(Run) { Name = $"Stream window {stream}", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _created.Wait();
        if (_failure is not null)
            throw _failure;
    }

    public nint Handle => (nint)_hwnd.Value;

    /// <summary>The overlay's menu is open, so keys go to it; any thread.</summary>
    public bool MenuOpen => _overlay.MenuOpen;

    /// <summary>Window thread.</summary>
    public bool IsFullScreen => _fullScreen;

    /// <summary>The window is the active window; any thread.</summary>
    public bool IsActive => Volatile.Read(ref _active);

    /// <summary>The mouse is captured now, or would be once the menu closes; window thread.</summary>
    public bool CapturesMouse => !Volatile.Read(ref _hostCursorVisible) != _invertCapture;

    /// <summary>Points the window at the stream that replaces its current one; any thread.</summary>
    public void SetVideo(byte stream, int videoWidth, int videoHeight)
    {
        Volatile.Write(ref _videoWidth, videoWidth);
        Volatile.Write(ref _videoHeight, videoHeight);
        Volatile.Write(ref _stream, stream);
    }

    /// <summary>A key for the open menu; any thread.</summary>
    public void PostMenuKey(uint virtualKey) => PInvoke.PostMessage(_hwnd, AppMenuKey, new WPARAM(virtualKey), default);

    /// <summary>The window's client size when it was created, for the presenter's first back buffer.</summary>
    public (int Width, int Height) InitialClientSize { get; private set; }

    /// <summary>The cursor the host shows, by the host's id; any thread.</summary>
    public void SetHostCursor(uint id, bool visible)
    {
        Volatile.Write(ref _hostCursorId, id);
        Volatile.Write(ref _hostCursorVisible, visible);
        PInvoke.PostMessage(_hwnd, AppCursor, default, default);
    }

    /// <summary>A local shortcut (by virtual-key code) the keyboard hook caught; any thread.</summary>
    public void PostHotkey(uint virtualKey) => PInvoke.PostMessage(_hwnd, AppHotkey, new WPARAM(virtualKey), default);

    /// <summary>Sets the title bar text; any thread.</summary>
    public void SetTitle(string title)
    {
        Volatile.Write(ref _title, title);
        PInvoke.PostMessage(_hwnd, AppTitle, default, default);
    }

    /// <summary>Destroys the window once nothing draws into it any more; any thread.</summary>
    public void Close()
    {
        _closing = true;
        if (_thread.IsAlive)
            PInvoke.PostMessage(_hwnd, PInvoke.WM_CLOSE, default, default);

        if (Thread.CurrentThread != _thread)
            _thread.Join();
    }

    private void Run()
    {
        try
        {
            RegisterClass();
            _self = GCHandle.Alloc(this);
            var (width, height) = InitialSize();
            fixed (char* className = ClassName)
            fixed (char* title = _title)
            {
                _hwnd = PInvoke.CreateWindowEx(
                    0, className, title, WINDOW_STYLE.WS_OVERLAPPEDWINDOW,
                    PInvoke.CW_USEDEFAULT, PInvoke.CW_USEDEFAULT, width, height,
                    HWND.Null, HMENU.Null, PInvoke.GetModuleHandle((PCWSTR)null), (void*)GCHandle.ToIntPtr(_self));
            }

            if (_hwnd.IsNull)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());

            RECT client;
            PInvoke.GetClientRect(_hwnd, &client);
            _clientWidth = client.right;
            _clientHeight = client.bottom;
            InitialClientSize = (_clientWidth, _clientHeight);
            _scale = PInvoke.GetDpiForWindow(_hwnd) / 96f;
            _overlay.SetClientSize(_clientWidth, _clientHeight, _scale);

            var device = new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x02, hwndTarget = _hwnd };
            PInvoke.RegisterRawInputDevices(&device, 1, (uint)sizeof(RAWINPUTDEVICE));
            PInvoke.ShowWindow(_hwnd, SHOW_WINDOW_CMD.SW_SHOWNORMAL);
        }
        catch (Exception e)
        {
            _failure = e;
            _created.Set();
            return;
        }

        _created.Set();
        MSG message;
        while (PInvoke.GetMessage(&message, HWND.Null, 0, 0) > 0)
        {
            PInvoke.TranslateMessage(&message);
            PInvoke.DispatchMessage(&message);
        }

        _self.Free();
        UnregisterClass();
    }

    /// <summary>The stream at its own size, or scaled down to fit most of the primary monitor's work area.</summary>
    private (int Width, int Height) InitialSize()
    {
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        PInvoke.GetMonitorInfo(PInvoke.MonitorFromWindow(HWND.Null, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTOPRIMARY), &info);
        var work = info.rcWork;
        var (_, _, width, height) = Video.StreamLayout.Fit(
            Math.Min(_videoWidth, (work.right - work.left) * 9 / 10), Math.Min(_videoHeight, (work.bottom - work.top) * 9 / 10), _videoWidth, _videoHeight);
        var frame = new RECT { right = width, bottom = height };
        PInvoke.AdjustWindowRectEx(&frame, WINDOW_STYLE.WS_OVERLAPPEDWINDOW, false, 0);
        return (frame.right - frame.left, frame.bottom - frame.top);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static LRESULT WindowProc(HWND hwnd, uint message, WPARAM wParam, LPARAM lParam)
    {
        if (message == PInvoke.WM_NCCREATE)
        {
            var create = (CREATESTRUCTW*)lParam.Value;
            NativeWindow.SetWindowLongPtr((nint)hwnd.Value, NativeWindow.GwlpUserData, (nint)create->lpCreateParams);
        }

        var handle = NativeWindow.GetWindowLongPtr((nint)hwnd.Value, NativeWindow.GwlpUserData);
        if (handle != 0 && GCHandle.FromIntPtr(handle).Target is StreamWindow window)
        {
            try
            {
                if (window.OnMessage(hwnd, message, wParam, lParam, out var result))
                    return result;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"Stream window: {e}");
            }
        }

        return PInvoke.DefWindowProc(hwnd, message, wParam, lParam);
    }

    private bool OnMessage(HWND hwnd, uint message, WPARAM wParam, LPARAM lParam, out LRESULT result)
    {
        result = default;
        switch (message)
        {
            case PInvoke.WM_SIZE:
                _clientWidth = LowWord(lParam);
                _clientHeight = HighWord(lParam);
                _overlay.SetClientSize(_clientWidth, _clientHeight, _scale);
                _events.OnResized(_clientWidth, _clientHeight);
                UpdateClip();
                return true;
            case PInvoke.WM_DPICHANGED:
                _scale = HighWord(wParam) / 96f;
                _overlay.SetClientSize(_clientWidth, _clientHeight, _scale);
                if (!_fullScreen)
                {
                    var suggested = (RECT*)lParam.Value;
                    PInvoke.SetWindowPos(
                        hwnd, HWND.Null, suggested->left, suggested->top, suggested->right - suggested->left, suggested->bottom - suggested->top,
                        SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
                }

                return true;
            case PInvoke.WM_MOVE:
                UpdateClip();
                return true;
            case PInvoke.WM_ACTIVATE:
                Volatile.Write(ref _active, (wParam.Value & 0xFFFF) != PInvoke.WA_INACTIVE);
                if (!_active)
                {
                    _input.ReleaseAll();
                    _overlay.CloseMenu();
                }

                UpdateCapture();
                if (_active)
                    _events.OnActivated();

                return true;
            case PInvoke.WM_SETCURSOR when (lParam.Value & 0xFFFF) == PInvoke.HTCLIENT:
                ApplyCursor();
                result = new LRESULT(1);
                return true;
            case PInvoke.WM_MOUSEMOVE when !_captured:
                (_mouseX, _mouseY) = (SignedLowWord(lParam), SignedHighWord(lParam));
                if (_hostButtons == 0 && _overlay.OnMouseMove(_mouseX, _mouseY))
                {
                    ApplyCursor();
                    return true;
                }

                var (x, y) = Video.StreamLayout.ToVideo(_mouseX, _mouseY, _clientWidth, _clientHeight, Volatile.Read(ref _videoWidth), Volatile.Read(ref _videoHeight));
                _input.MoveAbsolute((byte)Volatile.Read(ref _stream), x, y);
                return true;
            case PInvoke.WM_LBUTTONDOWN or PInvoke.WM_LBUTTONUP when !_captured:
                MouseButtonMessage(MouseButton.Left, message == PInvoke.WM_LBUTTONDOWN, lParam);
                return true;
            case PInvoke.WM_RBUTTONDOWN or PInvoke.WM_RBUTTONUP when !_captured:
                MouseButtonMessage(MouseButton.Right, message == PInvoke.WM_RBUTTONDOWN, lParam);
                return true;
            case PInvoke.WM_MBUTTONDOWN or PInvoke.WM_MBUTTONUP when !_captured:
                MouseButtonMessage(MouseButton.Middle, message == PInvoke.WM_MBUTTONDOWN, lParam);
                return true;
            case PInvoke.WM_XBUTTONDOWN or PInvoke.WM_XBUTTONUP when !_captured:
                MouseButtonMessage(HighWord(wParam) == PInvoke.XBUTTON1 ? MouseButton.X1 : MouseButton.X2, message == PInvoke.WM_XBUTTONDOWN, lParam);
                result = new LRESULT(1);
                return true;
            case PInvoke.WM_MOUSEWHEEL when !_captured:
                if (!_overlay.OnOtherInput(closeMenu: false))
                    _input.Wheel(0, (short)HighWord(wParam));

                return true;
            case PInvoke.WM_MOUSEHWHEEL when !_captured:
                if (!_overlay.OnOtherInput(closeMenu: false))
                    _input.Wheel((short)HighWord(wParam), 0);

                return true;
            case PInvoke.WM_INPUT when _captured:
                RawMouse(lParam);
                return false;
            case AppCursor:
                UpdateCapture();
                ApplyCursor();
                return true;
            case AppHotkey:
                Hotkey((uint)wParam.Value);
                return true;
            case AppMenuKey:
                _overlay.OnKey((uint)wParam.Value);
                return true;
            case AppTitle:
                fixed (char* title = Volatile.Read(ref _title))
                    PInvoke.SetWindowText(hwnd, title);

                return true;
            case PInvoke.WM_CLOSE when _closing:
                PInvoke.DestroyWindow(hwnd);
                return true;
            case PInvoke.WM_CLOSE:
                // The swap chain must go before the window does, so the owner tears down first.
                _input.ReleaseAll();
                _events.OnCloseRequested();
                return true;
            case PInvoke.WM_DESTROY:
                PInvoke.ClipCursor(null);
                _input.ReleaseAll();
                PInvoke.PostQuitMessage(0);
                return true;
            default:
                return false;
        }
    }

    /// <summary>A press goes to the overlay or the host, and its release follows it there whatever changed meanwhile.</summary>
    private void MouseButtonMessage(MouseButton button, bool down, LPARAM lParam)
    {
        var (x, y) = (SignedLowWord(lParam), SignedHighWord(lParam));
        if (down)
        {
            var overlay = button == MouseButton.Left ? _hostButtons == 0 && _overlay.OnLeftDown(x, y) : _overlay.OnOtherInput(closeMenu: true);
            InputPacket.SetDown(ref _overlayButtons, button, overlay);
            InputPacket.SetDown(ref _hostButtons, button, !overlay);
            if (!overlay)
                _input.Button(button, true);
        }
        else if (InputPacket.IsDown(_overlayButtons, button))
        {
            InputPacket.SetDown(ref _overlayButtons, button, false);
            if (button == MouseButton.Left)
                _overlay.OnLeftUp(x, y);
        }
        else
        {
            HostButton(button, false);
        }

        HoldMouse();
        UpdateCapture();
        ApplyCursor();
    }

    private void HostButton(MouseButton button, bool down)
    {
        InputPacket.SetDown(ref _hostButtons, button, down);
        _input.Button(button, down);
    }

    /// <summary>Keeps receiving the mouse while a button is held, even outside the window.</summary>
    private void HoldMouse()
    {
        if ((_hostButtons | _overlayButtons) != 0)
            PInvoke.SetCapture(_hwnd);
        else
            PInvoke.ReleaseCapture();
    }

    private void RawMouse(LPARAM lParam)
    {
        fixed (byte* buffer = _rawBuffer)
        {
            var size = (uint)_rawBuffer.Length;
            if (PInvoke.GetRawInputData(new HRAWINPUT(lParam.Value), RAW_INPUT_DATA_COMMAND_FLAGS.RID_INPUT, buffer, &size, (uint)sizeof(RAWINPUTHEADER)) == unchecked((uint)-1))
                return;

            var raw = (RAWINPUT*)buffer;
            if (raw->header.dwType != (uint)RID_DEVICE_INFO_TYPE.RIM_TYPEMOUSE)
                return;

            ref var mouse = ref raw->data.mouse;
            if ((mouse.usFlags & MOUSE_STATE.MOUSE_MOVE_ABSOLUTE) == 0 && (mouse.lLastX != 0 || mouse.lLastY != 0))
                _input.MoveRelative(mouse.lLastX, mouse.lLastY);

            var flags = (uint)mouse.Anonymous.Anonymous.usButtonFlags;
            RawButton(flags, PInvoke.RI_MOUSE_LEFT_BUTTON_DOWN, PInvoke.RI_MOUSE_LEFT_BUTTON_UP, MouseButton.Left);
            RawButton(flags, PInvoke.RI_MOUSE_RIGHT_BUTTON_DOWN, PInvoke.RI_MOUSE_RIGHT_BUTTON_UP, MouseButton.Right);
            RawButton(flags, PInvoke.RI_MOUSE_MIDDLE_BUTTON_DOWN, PInvoke.RI_MOUSE_MIDDLE_BUTTON_UP, MouseButton.Middle);
            RawButton(flags, PInvoke.RI_MOUSE_BUTTON_4_DOWN, PInvoke.RI_MOUSE_BUTTON_4_UP, MouseButton.X1);
            RawButton(flags, PInvoke.RI_MOUSE_BUTTON_5_DOWN, PInvoke.RI_MOUSE_BUTTON_5_UP, MouseButton.X2);
            var wheel = (short)mouse.Anonymous.Anonymous.usButtonData;
            if ((flags & PInvoke.RI_MOUSE_WHEEL) != 0)
                _input.Wheel(0, wheel);

            if ((flags & PInvoke.RI_MOUSE_HWHEEL) != 0)
                _input.Wheel(wheel, 0);
        }
    }

    private void RawButton(uint flags, uint down, uint up, MouseButton button)
    {
        if ((flags & down) != 0)
            HostButton(button, true);

        if ((flags & up) != 0)
            HostButton(button, false);

        if ((flags & (down | up)) != 0)
            HoldMouse();
    }

    private void Hotkey(uint virtualKey)
    {
        switch (virtualKey)
        {
            case 'F':
                ToggleFullScreen();
                break;
            case 'M':
                ToggleCapture();
                break;
            case 'O':
                _overlay.ToggleMenuFromKeyboard();
                break;
            case 'Q':
                _events.OnDisconnectRequested();
                break;
            case (uint)DirectN.VIRTUAL_KEY.VK_END:
                _events.OnSecureAttentionRequested();
                break;
        }
    }

    /// <summary>Inverts the capture rule; window thread.</summary>
    public void ToggleCapture()
    {
        _invertCapture = !_invertCapture;
        UpdateCapture();
    }

    private void OnMenuChanged(bool open)
    {
        // Keys and buttons held when the menu opened would otherwise stay down on the host.
        if (open)
            _input.ReleaseAll();

        UpdateCapture();
        ApplyCursor();
    }

    /// <summary>
    /// Captures the mouse while the window is active and the host hides its cursor, unless inverted by the user, and
    /// never while the overlay's menu is open or holds a button, so the menu can be clicked. Keys and host buttons
    /// stay held across the change: the host hides its cursor as the user types, and a game may as a button drags.
    /// </summary>
    private void UpdateCapture()
    {
        var capture = _active && CapturesMouse && !_overlay.MenuOpen && _overlayButtons == 0;
        if (capture == _captured)
            return;

        _captured = capture;
        UpdateClip();
        ApplyCursor();
    }

    private void UpdateClip()
    {
        if (!_captured)
        {
            PInvoke.ClipCursor(null);
            return;
        }

        RECT client;
        PInvoke.GetClientRect(_hwnd, &client);
        var topLeft = new System.Drawing.Point(client.left, client.top);
        var bottomRight = new System.Drawing.Point(client.right, client.bottom);
        PInvoke.ClientToScreen(_hwnd, &topLeft);
        PInvoke.ClientToScreen(_hwnd, &bottomRight);
        var clip = new RECT { left = topLeft.X, top = topLeft.Y, right = bottomRight.X, bottom = bottomRight.Y };
        PInvoke.ClipCursor(&clip);
    }

    private void ApplyCursor()
    {
        if (!_captured && _overlay.WantsCursor(_mouseX, _mouseY))
            PInvoke.SetCursor(s_arrow);
        else if (_captured || !Volatile.Read(ref _hostCursorVisible))
            PInvoke.SetCursor(HCURSOR.Null);
        else if (_cursors.Get(Volatile.Read(ref _hostCursorId), PictureScale()) is var cursor and not 0)
            PInvoke.SetCursor(new HCURSOR(cursor));
        else
            PInvoke.SetCursor(s_arrow);
    }

    /// <summary>Window pixels per pixel of the host's monitor, as the picture is shown, so the cursor covers as much of it as on the host.</summary>
    private double PictureScale()
    {
        var videoWidth = Volatile.Read(ref _videoWidth);
        var (_, _, width, _) = Video.StreamLayout.Fit(_clientWidth, _clientHeight, videoWidth, Volatile.Read(ref _videoHeight));
        return videoWidth > 0 && width > 0 ? (double)width / videoWidth : 1;
    }

    /// <summary>Window thread.</summary>
    public void ToggleFullScreen()
    {
        if (!_fullScreen)
        {
            RECT window;
            PInvoke.GetWindowRect(_hwnd, &window);
            _windowedRect = window;
            _windowedStyle = (WINDOW_STYLE)NativeWindow.GetWindowLongPtr(Handle, NativeWindow.GwlStyle);
            var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
            PInvoke.GetMonitorInfo(PInvoke.MonitorFromWindow(_hwnd, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTONEAREST), &info);
            var m = info.rcMonitor;
            NativeWindow.SetWindowLongPtr(Handle, NativeWindow.GwlStyle, unchecked((nint)(uint)(WINDOW_STYLE.WS_POPUP | WINDOW_STYLE.WS_VISIBLE)));
            PInvoke.SetWindowPos(_hwnd, HWND.Null, m.left, m.top, m.right - m.left, m.bottom - m.top, SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED | SET_WINDOW_POS_FLAGS.SWP_NOOWNERZORDER);
        }
        else
        {
            var r = _windowedRect;
            NativeWindow.SetWindowLongPtr(Handle, NativeWindow.GwlStyle, (nint)(uint)_windowedStyle);
            PInvoke.SetWindowPos(_hwnd, HWND.Null, r.left, r.top, r.right - r.left, r.bottom - r.top, SET_WINDOW_POS_FLAGS.SWP_FRAMECHANGED | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOOWNERZORDER);
        }

        _fullScreen = !_fullScreen;
    }

    private static void RegisterClass()
    {
        lock (s_classLock)
        {
            if (s_classUsers++ > 0)
                return;

            fixed (char* name = ClassName)
            {
                var windowClass = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    style = WNDCLASS_STYLES.CS_HREDRAW | WNDCLASS_STYLES.CS_VREDRAW,
                    lpfnWndProc = &WindowProc,
                    hInstance = PInvoke.GetModuleHandle((PCWSTR)null),
                    hIcon = PInvoke.LoadIcon(PInvoke.GetModuleHandle((PCWSTR)null), (char*)AppIconId),
                    lpszClassName = name,
                };
                if (PInvoke.RegisterClassEx(&windowClass) == 0)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
    }

    private static void UnregisterClass()
    {
        lock (s_classLock)
        {
            if (--s_classUsers > 0)
                return;

            fixed (char* name = ClassName)
                PInvoke.UnregisterClass(name, PInvoke.GetModuleHandle((PCWSTR)null));
        }
    }

    private static int LowWord(LPARAM value) => (int)(value.Value & 0xFFFF);

    private static int HighWord(LPARAM value) => (int)((value.Value >> 16) & 0xFFFF);

    private static int HighWord(WPARAM value) => (int)((value.Value >> 16) & 0xFFFF);

    private static int SignedLowWord(LPARAM value) => (short)(value.Value & 0xFFFF);

    private static int SignedHighWord(LPARAM value) => (short)((value.Value >> 16) & 0xFFFF);
}
