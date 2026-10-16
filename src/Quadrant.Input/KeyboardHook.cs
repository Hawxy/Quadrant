using System.Runtime.InteropServices;
using Quadrant.Protocol;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Quadrant.Input;

public interface IKeyboardHandler
{
    /// <summary>
    /// Called on the hook thread for every physical key event, before Windows acts on it. Return true to swallow the
    /// key; return quickly, since Windows drops hooks that stall it.
    /// </summary>
    /// <param name="keyCode">An <see cref="InputPacket.KeyCode"/>.</param>
    /// <param name="virtualKey">The key's virtual-key code, for local shortcuts.</param>
    bool OnKey(ushort keyCode, bool down, uint virtualKey);
}

/// <summary>
/// A low-level keyboard hook on its own thread. It sees keys that never reach a window as messages, such as the
/// Windows key and Alt+Tab, so a stream window can send them to the host instead. Injected keys are passed on, so
/// the client never forwards keys a host on the same machine injected. One per process.
/// </summary>
public sealed unsafe class KeyboardHook : IDisposable
{
    private static IKeyboardHandler? s_handler;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _started = new();
    private uint _threadId;
    private Exception? _failure;

    public KeyboardHook(IKeyboardHandler handler)
    {
        if (Interlocked.CompareExchange(ref s_handler, handler, null) is not null)
            throw new InvalidOperationException("A keyboard hook is already installed in this process.");

        _thread = new Thread(Run) { Name = "Keyboard hook", IsBackground = true };
        _thread.Start();
        _started.Wait();
        if (_failure is not null)
        {
            s_handler = null;
            throw _failure;
        }
    }

    private void Run()
    {
        _threadId = PInvoke.GetCurrentThreadId();
        var hook = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_KEYBOARD_LL, &HookProc, PInvoke.GetModuleHandle((PCWSTR)null), 0);
        if (hook.IsNull)
        {
            _failure = new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            _started.Set();
            return;
        }

        _started.Set();
        try
        {
            MSG message;
            while (PInvoke.GetMessage(&message, HWND.Null, 0, 0) > 0)
            {
            }
        }
        finally
        {
            PInvoke.UnhookWindowsHookEx(hook);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static LRESULT HookProc(int code, WPARAM wParam, LPARAM lParam)
    {
        if (code >= 0 && s_handler is { } handler)
        {
            var key = (KBDLLHOOKSTRUCT*)lParam.Value;
            var injected = (key->flags & KBDLLHOOKSTRUCT_FLAGS.LLKHF_INJECTED) != 0;
            var scanCode = key->scanCode & 0xFF;
            if (!injected && scanCode != 0)
            {
                var message = (uint)wParam.Value;
                var down = message is PInvoke.WM_KEYDOWN or PInvoke.WM_SYSKEYDOWN;
                var extended = (key->flags & KBDLLHOOKSTRUCT_FLAGS.LLKHF_EXTENDED) != 0;
                try
                {
                    if (handler.OnKey(InputPacket.KeyCode((ushort)scanCode, extended), down, key->vkCode))
                        return new LRESULT(1);
                }
                catch (Exception e)
                {
                    // An exception must not cross into Windows; the key goes to the local machine instead.
                    Console.Error.WriteLine($"Keyboard hook: {e.Message}");
                }
            }
        }

        return PInvoke.CallNextHookEx(HHOOK.Null, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (_threadId != 0)
            PInvoke.PostThreadMessage(_threadId, PInvoke.WM_QUIT, default, default);

        _thread.Join();
        _started.Dispose();
        s_handler = null;
    }
}
