using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Quadrant.Protocol;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Memory;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Quadrant.Input;

/// <summary>
/// The Windows clipboard, shared with the other end of a session. A message-only window on its own thread hears of
/// changes and does every read and write. Only <see cref="ClipboardContent.Formats"/> are read or written, so a peer
/// cannot put files or other programs' data on this PC's clipboard.
/// </summary>
public sealed unsafe class SharedClipboard : IDisposable
{
    private const string ClassName = "QuadrantClipboard";
    private const uint AppWork = PInvoke.WM_APP + 1;
    private const uint UnicodeText = 13;
    private const uint DibV5 = 17;
    private const int OpenAttempts = 10;

    /// <summary>HWND_MESSAGE: the parent of message-only windows.</summary>
    private static readonly HWND MessageOnly = new((void*)-3);

    private static readonly Lock s_classLock = new();
    private static int s_classUsers;

    [ThreadStatic]
    private static SharedClipboard? t_current;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _created = new();
    private readonly ConcurrentQueue<Action> _work = new();
    private readonly Dictionary<string, uint> _formats = [];
    private HWND _hwnd;
    private Exception? _failure;
    private volatile bool _closed;

    public SharedClipboard()
    {
        _thread = new Thread(Run) { Name = "Clipboard", IsBackground = true };
        _thread.Start();
        _created.Wait();
        if (_failure is not null)
            throw _failure;
    }

    /// <summary>Another program changed the clipboard. Raised on the clipboard's thread, so handlers return quickly.</summary>
    public event Action? Changed;

    /// <summary>The shared formats on the clipboard, up to <see cref="ClipboardContent.MaxLength"/> in all; null when it holds none.</summary>
    public Task<ClipboardContent?> ReadAsync() => Post(Read);

    /// <summary>Replaces the clipboard with <paramref name="content"/>; formats that are not shared are left out.</summary>
    public Task WriteAsync(ClipboardContent content) => Post(() =>
    {
        Write(content);
        return true;
    });

    private Task<T> Post<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Enqueue(() =>
        {
            if (_closed)
            {
                done.TrySetCanceled();
                return;
            }

            try
            {
                done.TrySetResult(work());
            }
            catch (Exception e)
            {
                done.TrySetException(e);
            }
        });
        if (_closed || !PInvoke.PostMessage(_hwnd, AppWork, default, default))
            done.TrySetCanceled();

        return done.Task;
    }

    private void Run()
    {
        var registered = false;
        try
        {
            RegisterClass();
            registered = true;
            t_current = this;
            fixed (char* className = ClassName)
            {
                _hwnd = PInvoke.CreateWindowEx(0, className, null, 0, 0, 0, 0, 0, MessageOnly, HMENU.Null, PInvoke.GetModuleHandle((PCWSTR)null), null);
            }

            if (_hwnd.IsNull || !PInvoke.AddClipboardFormatListener(_hwnd))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        }
        catch (Exception e)
        {
            _failure = e;
            if (!_hwnd.IsNull)
                PInvoke.DestroyWindow(_hwnd);

            if (registered)
                UnregisterClass();

            _created.Set();
            return;
        }

        _created.Set();
        MSG message;
        while (PInvoke.GetMessage(&message, HWND.Null, 0, 0) > 0)
            PInvoke.DispatchMessage(&message);

        _closed = true;
        while (_work.TryDequeue(out var work))
            work();

        UnregisterClass();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static LRESULT WindowProc(HWND hwnd, uint message, WPARAM wParam, LPARAM lParam)
    {
        if (t_current is { } self)
        {
            try
            {
                switch (message)
                {
                    case PInvoke.WM_CLIPBOARDUPDATE:
                        // This window owns the clipboard after writing what the peer sent.
                        if (PInvoke.GetClipboardOwner() != hwnd)
                            self.Changed?.Invoke();

                        return default;
                    case AppWork:
                        while (self._work.TryDequeue(out var work))
                            work();

                        return default;
                    case PInvoke.WM_DESTROY:
                        PInvoke.RemoveClipboardFormatListener(hwnd);
                        PInvoke.PostQuitMessage(0);
                        return default;
                }
            }
            catch (Exception e)
            {
                // An exception must not cross into Windows.
                Console.Error.WriteLine($"Clipboard: {e.Message}");
            }
        }

        return PInvoke.DefWindowProc(hwnd, message, wParam, lParam);
    }

    private ClipboardContent? Read()
    {
        if (!Open())
            return null;

        try
        {
            var items = new List<ClipboardItem>();
            long total = 0;
            foreach (var format in ClipboardContent.Formats)
            {
                var id = FormatId(format);
                if (id == 0 || !PInvoke.IsClipboardFormatAvailable(id))
                    continue;

                var memory = new HGLOBAL(PInvoke.GetClipboardData(id).Value);
                var size = (long)PInvoke.GlobalSize(memory);
                if (size == 0 || total + size > ClipboardContent.MaxLength)
                    continue;

                var data = PInvoke.GlobalLock(memory);
                if (data is null)
                    continue;

                try
                {
                    var bytes = new ReadOnlySpan<byte>(data, (int)size);
                    if (format == ClipboardContent.Text)
                        bytes = bytes[..TextLength(bytes)];

                    items.Add(new ClipboardItem(format, bytes.ToArray()));
                    total += bytes.Length;
                }
                finally
                {
                    PInvoke.GlobalUnlock(memory);
                }
            }

            return items.Count == 0 ? null : new ClipboardContent(items);
        }
        finally
        {
            PInvoke.CloseClipboard();
        }
    }

    private void Write(ClipboardContent content)
    {
        if (!Open())
            throw new IOException("Another program kept the clipboard open.");

        try
        {
            if (!PInvoke.EmptyClipboard())
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());

            foreach (var item in content.Items)
            {
                var id = ClipboardContent.Formats.Contains(item.Format) ? FormatId(item.Format) : 0;
                if (id == 0)
                    continue;

                var data = item.Format == ClipboardContent.Text ? TerminatedText(item.Data) : item.Data;
                if (data.Length == 0)
                    continue;

                var memory = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, (nuint)data.Length);
                if (memory.IsNull)
                    continue;

                var target = PInvoke.GlobalLock(memory);
                data.CopyTo(new Span<byte>(target, data.Length));
                PInvoke.GlobalUnlock(memory);

                // The clipboard owns the memory once it takes it.
                if (PInvoke.SetClipboardData(id, new HANDLE(memory.Value)).IsNull)
                    PInvoke.GlobalFree(memory);
            }
        }
        finally
        {
            PInvoke.CloseClipboard();
        }
    }

    /// <summary>Another program may hold the clipboard open for a moment.</summary>
    private bool Open()
    {
        for (var attempt = 0; attempt < OpenAttempts; attempt++)
        {
            if (PInvoke.OpenClipboard(_hwnd))
                return true;

            Thread.Sleep(20);
        }

        return false;
    }

    private uint FormatId(string format)
    {
        switch (format)
        {
            case ClipboardContent.Text:
                return UnicodeText;
            case ClipboardContent.Image:
                return DibV5;
        }

        if (!_formats.TryGetValue(format, out var id))
        {
            fixed (char* name = format)
                id = PInvoke.RegisterClipboardFormat(name);

            _formats[format] = id;
        }

        return id;
    }

    /// <summary>The text up to and including its first null, which Windows may follow with unused bytes.</summary>
    internal static int TextLength(ReadOnlySpan<byte> text)
    {
        var end = MemoryMarshal.Cast<byte, char>(text).IndexOf('\0');
        return end < 0 ? text.Length & ~1 : (end + 1) * 2;
    }

    /// <summary>UTF-16 text that ends in a null, as Windows expects of CF_UNICODETEXT.</summary>
    internal static byte[] TerminatedText(byte[] text)
    {
        var length = TextLength(text);
        var chars = MemoryMarshal.Cast<byte, char>(text.AsSpan(0, length));
        if (chars.Length > 0 && chars[^1] == '\0')
            return text.AsSpan(0, length).ToArray();

        var terminated = new byte[length + 2];
        text.AsSpan(0, length).CopyTo(terminated);
        return terminated;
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
                    lpfnWndProc = &WindowProc,
                    hInstance = PInvoke.GetModuleHandle((PCWSTR)null),
                    lpszClassName = name,
                };
                if (PInvoke.RegisterClassEx(&windowClass) == 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    s_classUsers--;
                    throw new System.ComponentModel.Win32Exception(error);
                }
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

    public void Dispose()
    {
        if (_thread.IsAlive && !_hwnd.IsNull)
            PInvoke.PostMessage(_hwnd, PInvoke.WM_CLOSE, default, default);

        _thread.Join();
        _created.Dispose();
    }
}
