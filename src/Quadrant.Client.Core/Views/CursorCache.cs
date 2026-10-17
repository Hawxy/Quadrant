using Quadrant.Protocol;
using Windows.Win32;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Quadrant.Client.Views;

/// <summary>The host's cursors as local cursors, by the host's id. Thread-safe.</summary>
internal sealed unsafe class CursorCache : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<uint, nint> _cursors = [];

    /// <summary>Cursors of an earlier connection, which a window may still show; destroyed with the cache.</summary>
    private readonly List<nint> _retired = [];

    public void Add(CursorShape shape)
    {
        var cursor = Create(shape);
        if (cursor == 0)
            return;

        lock (_lock)
        {
            if (_cursors.Remove(shape.Id, out var old))
                PInvoke.DestroyIcon(new HICON(old));

            _cursors[shape.Id] = cursor;
        }
    }

    /// <summary>The cursor for an id, or 0 when its image never arrived (the default cursor is shown then).</summary>
    public nint Get(uint id)
    {
        lock (_lock)
            return _cursors.GetValueOrDefault(id);
    }

    private static nint Create(CursorShape shape)
    {
        int width = shape.Width, height = shape.Height;
        var monochrome = shape.Color.Length == 0;
        var maskRows = CursorShape.MaskRows(height, monochrome);
        if (width == 0 || height == 0 || shape.Mask.Length < CursorShape.MaskStride(width) * maskRows || (!monochrome && shape.Color.Length < width * height * 4))
            return 0;

        HBITMAP mask, color = HBITMAP.Null;
        fixed (byte* bits = shape.Mask)
            mask = PInvoke.CreateBitmap(width, maskRows, 1, 1, bits);

        try
        {
            if (!monochrome)
            {
                var info = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = (uint)sizeof(BITMAPINFOHEADER),
                        biWidth = width,
                        biHeight = -height,
                        biPlanes = 1,
                        biBitCount = 32,
                    },
                };
                void* pixels;
                color = PInvoke.CreateDIBSection(HDC.Null, &info, DIB_USAGE.DIB_RGB_COLORS, &pixels, default, 0);
                if (color.IsNull)
                    return 0;

                shape.Color.AsSpan(0, width * height * 4).CopyTo(new Span<byte>(pixels, width * height * 4));
            }

            var icon = new ICONINFO { fIcon = false, xHotspot = shape.HotX, yHotspot = shape.HotY, hbmMask = mask, hbmColor = color };
            return (nint)PInvoke.CreateIconIndirect(&icon).Value;
        }
        finally
        {
            PInvoke.DeleteObject(new HGDIOBJ(mask.Value));
            if (!color.IsNull)
                PInvoke.DeleteObject(new HGDIOBJ(color.Value));
        }
    }

    /// <summary>Forgets every id, as a new connection numbers its cursors from the start again.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _retired.AddRange(_cursors.Values);
            _cursors.Clear();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var cursor in _cursors.Values)
                PInvoke.DestroyIcon(new HICON(cursor));

            foreach (var cursor in _retired)
                PInvoke.DestroyIcon(new HICON(cursor));

            _cursors.Clear();
            _retired.Clear();
        }
    }
}
