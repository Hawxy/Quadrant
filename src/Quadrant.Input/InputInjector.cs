using Quadrant.Interop;
using Quadrant.Protocol;
using Windows.Win32;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Quadrant.Input;

/// <summary>Maps a pixel in a stream's picture to the host's virtual-desktop pixels.</summary>
public interface IInputLayout
{
    /// <summary>False for a stream the session does not know.</summary>
    bool TryMap(byte stream, int x, int y, out int desktopX, out int desktopY);
}

internal interface IInputSink
{
    void Send(ReadOnlySpan<INPUT> inputs);
}

/// <summary>
/// Replays the client's <see cref="PacketType.Input"/> datagrams on the host with SendInput. Events already applied
/// from an earlier datagram are skipped; after each datagram the injected key and button state is made to match the
/// client's, which repairs any loss. Keys are injected by scan code, so the host's keyboard layout applies, as it
/// would for a local keyboard. Single-threaded; does not allocate. Dispose once the thread that applies input has ended.
/// </summary>
public sealed class InputInjector : IDisposable
{
    private const int BatchCapacity = 64;

    private readonly IInputLayout _layout;
    private readonly IInputSink _sink;
    private readonly INPUT[] _batch = new INPUT[BatchCapacity];
    private readonly byte[] _keys = new byte[InputPacket.KeyStateLength];
    private int _count;
    private byte _buttons;
    private uint _lastEvent;

    public InputInjector(IInputLayout layout)
        : this(layout, new SystemInputSink())
    {
    }

    internal InputInjector(IInputLayout layout, IInputSink sink)
    {
        _layout = layout;
        _sink = sink;
    }

    /// <summary>An injector that describes each input on <paramref name="log"/> instead of sending it, for testing on the host's own desktop.</summary>
    public static InputInjector Logging(IInputLayout layout, TextWriter log) => new(layout, new LoggingInputSink(log));

    /// <summary>Applies the body of one input datagram.</summary>
    public void Apply(ReadOnlySpan<byte> body)
    {
        if (!InputPacket.TryReadHeader(body, out var newest, out var events, out var buttons))
            return;

        var first = newest - (uint)events + 1;
        for (var i = 0; i < events; i++)
        {
            if (first + (uint)i > _lastEvent)
                Apply(InputPacket.Event(body, i));
        }

        _lastEvent = Math.Max(_lastEvent, newest);
        Reconcile(InputPacket.KeyState(body), buttons);
        Flush();
    }

    /// <summary>Releases every key and button the client still holds, as when the session ends.</summary>
    public void ReleaseAll()
    {
        Reconcile(stackalloc byte[InputPacket.KeyStateLength], 0);
        Flush();
    }

    public void Dispose() => (_sink as IDisposable)?.Dispose();

    private void Apply(in InputEvent e)
    {
        switch (e.Kind)
        {
            // A repeated key down is the client's auto-repeat; injected keys do not repeat on their own. A release of
            // something not held is dropped, so an application never sees an up without its down.
            case InputEventKind.KeyDown:
                Key(e.Code, true);
                break;
            case InputEventKind.KeyUp when InputPacket.IsDown(_keys, e.Code):
                Key(e.Code, false);
                break;
            case InputEventKind.ButtonDown or InputEventKind.ButtonUp when e.Code <= (ushort)MouseButton.X2:
                if (InputPacket.IsDown(_buttons, (MouseButton)e.Code) != (e.Kind == InputEventKind.ButtonDown))
                    Button((MouseButton)e.Code, e.Kind == InputEventKind.ButtonDown);

                break;
            case InputEventKind.MoveAbsolute when _layout.TryMap(e.Stream, e.X, e.Y, out var x, out var y):
                MoveAbsolute(x, y);
                break;
            case InputEventKind.MoveRelative:
                Mouse(e.X, e.Y, 0, MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE);
                break;
            case InputEventKind.Wheel:
                if (e.Y != 0)
                    Mouse(0, 0, e.Y, MOUSE_EVENT_FLAGS.MOUSEEVENTF_WHEEL);

                if (e.X != 0)
                    Mouse(0, 0, e.X, MOUSE_EVENT_FLAGS.MOUSEEVENTF_HWHEEL);

                break;
        }
    }

    private void Reconcile(ReadOnlySpan<byte> keyState, byte buttons)
    {
        for (var i = 0; i < InputPacket.KeyStateLength; i++)
        {
            var differ = _keys[i] ^ keyState[i];
            for (var bit = 0; differ != 0; bit++, differ >>= 1)
            {
                if ((differ & 1) != 0)
                    Key((ushort)((i << 3) | bit), (keyState[i] & (1 << bit)) != 0);
            }
        }

        for (var b = MouseButton.Left; b <= MouseButton.X2; b++)
        {
            if (InputPacket.IsDown(_buttons, b) != InputPacket.IsDown(buttons, b))
                Button(b, InputPacket.IsDown(buttons, b));
        }
    }

    private void Key(ushort code, bool down)
    {
        InputPacket.SetDown(_keys, code, down);
        var flags = KEYBD_EVENT_FLAGS.KEYEVENTF_SCANCODE;
        if ((code & 0x100) != 0)
            flags |= KEYBD_EVENT_FLAGS.KEYEVENTF_EXTENDEDKEY;

        if (!down)
            flags |= KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP;

        ref var input = ref Next();
        input.type = INPUT_TYPE.INPUT_KEYBOARD;
        input.Anonymous.ki = new KEYBDINPUT { wScan = (ushort)(code & 0xFF), dwFlags = flags };
    }

    private void Button(MouseButton button, bool down)
    {
        InputPacket.SetDown(ref _buttons, button, down);
        var (flags, data) = button switch
        {
            MouseButton.Left => (down ? MOUSE_EVENT_FLAGS.MOUSEEVENTF_LEFTDOWN : MOUSE_EVENT_FLAGS.MOUSEEVENTF_LEFTUP, 0),
            MouseButton.Right => (down ? MOUSE_EVENT_FLAGS.MOUSEEVENTF_RIGHTDOWN : MOUSE_EVENT_FLAGS.MOUSEEVENTF_RIGHTUP, 0),
            MouseButton.Middle => (down ? MOUSE_EVENT_FLAGS.MOUSEEVENTF_MIDDLEDOWN : MOUSE_EVENT_FLAGS.MOUSEEVENTF_MIDDLEUP, 0),
            MouseButton.X1 => (down ? MOUSE_EVENT_FLAGS.MOUSEEVENTF_XDOWN : MOUSE_EVENT_FLAGS.MOUSEEVENTF_XUP, (int)PInvoke.XBUTTON1),
            _ => (down ? MOUSE_EVENT_FLAGS.MOUSEEVENTF_XDOWN : MOUSE_EVENT_FLAGS.MOUSEEVENTF_XUP, (int)PInvoke.XBUTTON2),
        };
        Mouse(0, 0, data, flags);
    }

    private void MoveAbsolute(int x, int y)
    {
        // Absolute coordinates span the virtual desktop as 0 to 65535.
        var left = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
        var top = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN);
        var width = Math.Max(PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN) - 1, 1);
        var height = Math.Max(PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN) - 1, 1);
        var nx = (int)((((long)Math.Clamp(x - left, 0, width) * 65535) + (width / 2)) / width);
        var ny = (int)((((long)Math.Clamp(y - top, 0, height) * 65535) + (height / 2)) / height);
        Mouse(nx, ny, 0, MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE | MOUSE_EVENT_FLAGS.MOUSEEVENTF_ABSOLUTE | MOUSE_EVENT_FLAGS.MOUSEEVENTF_VIRTUALDESK);
    }

    private void Mouse(int dx, int dy, int data, MOUSE_EVENT_FLAGS flags)
    {
        ref var input = ref Next();
        input.type = INPUT_TYPE.INPUT_MOUSE;
        input.Anonymous.mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = unchecked((uint)data), dwFlags = flags };
    }

    private ref INPUT Next()
    {
        if (_count == BatchCapacity)
            Flush();

        ref var input = ref _batch[_count++];
        input = default;
        return ref input;
    }

    private void Flush()
    {
        if (_count == 0)
            return;

        _sink.Send(_batch.AsSpan(0, _count));
        _count = 0;
    }

    private sealed class LoggingInputSink(TextWriter log) : IInputSink
    {
        public void Send(ReadOnlySpan<INPUT> inputs)
        {
            foreach (var input in inputs)
            {
                if (input.type == INPUT_TYPE.INPUT_KEYBOARD)
                    log.WriteLine($"Input: key 0x{input.Anonymous.ki.wScan:X2} {input.Anonymous.ki.dwFlags}");
                else
                    log.WriteLine($"Input: mouse {input.Anonymous.mi.dx},{input.Anonymous.mi.dy} data {(int)input.Anonymous.mi.mouseData} {input.Anonymous.mi.dwFlags}");
            }
        }
    }

    /// <summary>
    /// Sends from whichever desktop has input, so keys and clicks reach a UAC prompt or the lock screen too. The first
    /// thread to send keeps following the input desktop; another thread (a release at the end of the session) follows
    /// it for that one call. The input desktop changes rarely, so the sending thread checks it at most every 50 ms.
    /// </summary>
    private sealed unsafe class SystemInputSink : IInputSink, IDisposable
    {
        private const int FollowIntervalMilliseconds = 50;

        private readonly InputDesktop _desktop = new();
        private int _thread;
        private long _nextFollow;

        public void Send(ReadOnlySpan<INPUT> inputs)
        {
            if (_thread == 0)
                _thread = Environment.CurrentManagedThreadId;

            if (_thread == Environment.CurrentManagedThreadId)
            {
                var now = Environment.TickCount64;
                if (now >= _nextFollow)
                {
                    _desktop.Follow();
                    _nextFollow = now + FollowIntervalMilliseconds;
                }

                SendInput(inputs);
                return;
            }

            using var desktop = new InputDesktop();
            desktop.Follow();
            SendInput(inputs);
        }

        private static void SendInput(ReadOnlySpan<INPUT> inputs)
        {
            fixed (INPUT* first = inputs)
                PInvoke.SendInput((uint)inputs.Length, first, sizeof(INPUT));
        }

        public void Dispose() => _desktop.Dispose();
    }
}
