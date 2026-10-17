using Quadrant.Interop;
using Quadrant.Protocol;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Quadrant.Input;

/// <summary>
/// Follows the host's cursor (the one shown on the input desktop) so the client can show the same one. Each distinct
/// cursor gets an id and its image is read once; the client caches images by id. Poll from one thread, which it moves
/// to the input desktop.
/// </summary>
public sealed unsafe class CursorWatcher : IDisposable
{
    /// <summary>Larger cursors do not fit a control message; the client shows its default cursor for them.</summary>
    private const int MaxPixels = 16_000;

    private readonly Dictionary<nint, uint> _ids = [];
    private readonly InputDesktop _desktop = new();
    private uint _nextId = 1;
    private uint _id;
    private bool _visible;
    private bool _polled;

    /// <summary>
    /// Reads the cursor. Returns true when it changed since the last call; <paramref name="shape"/> is the image to
    /// send first when the cursor was not seen before.
    /// </summary>
    public bool Poll(out CursorShape? shape, out CursorState state)
    {
        shape = null;
        _desktop.Follow();
        var info = new CURSORINFO { cbSize = (uint)sizeof(CURSORINFO) };
        if (!PInvoke.GetCursorInfo(&info))
        {
            state = new CursorState(_id, _visible);
            return false;
        }

        // Games hide the cursor with ShowCursor(false) or by setting no cursor at all.
        var handle = (nint)info.hCursor.Value;
        var visible = (info.flags & CURSORINFO_FLAGS.CURSOR_SHOWING) != 0 && handle != 0;
        var id = _id;
        if (handle != 0 && !_ids.TryGetValue(handle, out id))
        {
            id = _nextId++;
            _ids[handle] = id;
            shape = ReadShape(info.hCursor, id);
        }

        var changed = !_polled || id != _id || visible != _visible;
        _polled = true;
        _id = id;
        _visible = visible;
        state = new CursorState(id, visible);
        return changed;
    }

    private static CursorShape? ReadShape(HCURSOR cursor, uint id)
    {
        ICONINFO icon;
        if (!PInvoke.GetIconInfo(new HICON(cursor.Value), &icon))
            return null;

        var dc = PInvoke.CreateCompatibleDC(HDC.Null);
        try
        {
            BITMAP mask;
            if (PInvoke.GetObject(new HGDIOBJ(icon.hbmMask.Value), sizeof(BITMAP), &mask) == 0)
                return null;

            var width = mask.bmWidth;
            var monochrome = icon.hbmColor.IsNull;
            var height = monochrome ? mask.bmHeight / 2 : mask.bmHeight;
            if (width <= 0 || height <= 0 || width * height > MaxPixels)
                return null;

            var maskRows = CursorShape.MaskRows(height, monochrome);
            var maskBits = ReadBits(dc, icon.hbmMask, width, maskRows, 1);
            var color = monochrome ? [] : ReadBits(dc, icon.hbmColor, width, height, 32);
            if (maskBits is null || color is null)
                return null;

            // GetDIBits pads rows to 32 bits; the message pads them to 16 as CreateBitmap expects.
            var dibStride = ((width + 31) / 32) * 4;
            var stride = CursorShape.MaskStride(width);
            var packed = new byte[stride * maskRows];
            for (var y = 0; y < maskRows; y++)
                maskBits.AsSpan(y * dibStride, stride).CopyTo(packed.AsSpan(y * stride));

            return new CursorShape(id, (ushort)icon.xHotspot, (ushort)icon.yHotspot, (ushort)width, (ushort)height, packed, color);
        }
        finally
        {
            PInvoke.DeleteDC(dc);
            PInvoke.DeleteObject(new HGDIOBJ(icon.hbmMask.Value));
            if (!icon.hbmColor.IsNull)
                PInvoke.DeleteObject(new HGDIOBJ(icon.hbmColor.Value));
        }
    }

    /// <summary>A bitmap's pixels as a top-down DIB with rows padded to 32 bits, or null on failure.</summary>
    private static byte[]? ReadBits(HDC dc, HBITMAP bitmap, int width, int height, ushort bitsPerPixel)
    {
        var stride = ((width * bitsPerPixel) + 31) / 32 * 4;
        var bits = new byte[stride * height];

        // Room for the header and a two-entry color table.
        var header = stackalloc byte[sizeof(BITMAPINFOHEADER) + (2 * sizeof(RGBQUAD))];
        var info = (BITMAPINFO*)header;
        info->bmiHeader = new BITMAPINFOHEADER
        {
            biSize = (uint)sizeof(BITMAPINFOHEADER),
            biWidth = width,
            biHeight = -height,
            biPlanes = 1,
            biBitCount = bitsPerPixel,
            biCompression = 0, // BI_RGB
        };

        fixed (byte* data = bits)
            return PInvoke.GetDIBits(dc, bitmap, 0, (uint)height, data, info, DIB_USAGE.DIB_RGB_COLORS) == height ? bits : null;
    }

    /// <summary>Call once the polling thread has ended.</summary>
    public void Dispose() => _desktop.Dispose();
}
