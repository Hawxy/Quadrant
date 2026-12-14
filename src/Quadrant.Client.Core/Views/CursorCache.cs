using Quadrant.Protocol;
using Windows.Win32;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Quadrant.Client.Views;

/// <summary>
/// The host's cursors as local cursors, by the host's id, each made at the size a window asks for: a cursor covers as
/// much of the picture as it covers of the host's screen. Thread-safe.
/// </summary>
internal sealed unsafe class CursorCache : IDisposable
{
    /// <summary>The largest cursor made, in pixels across.</summary>
    private const int MaxSize = 256;

    private readonly Lock _lock = new();
    private readonly Dictionary<uint, CursorShape> _shapes = [];
    private readonly Dictionary<(uint Id, int Width), nint> _cursors = [];

    /// <summary>Cursors a window may still show; destroyed with the cache.</summary>
    private readonly List<nint> _retired = [];

    public void Add(CursorShape shape)
    {
        lock (_lock)
        {
            Retire(shape.Id);
            _shapes[shape.Id] = shape;
        }
    }

    /// <summary>
    /// The cursor for an id, <paramref name="scale"/> times the size the host shows it at, or 0 when its image never
    /// arrived (the default cursor is shown then).
    /// </summary>
    public nint Get(uint id, double scale)
    {
        lock (_lock)
        {
            if (!_shapes.TryGetValue(id, out var shape))
                return 0;

            var width = ScaledWidth(shape.Width, scale);
            if (_cursors.TryGetValue((id, width), out var cursor))
                return cursor;

            var height = Math.Max(1, (int)Math.Round((double)shape.Height * width / shape.Width));
            cursor = Create(width == shape.Width ? shape : Scale(shape, width, height));
            if (cursor != 0)
                _cursors[(id, width)] = cursor;

            return cursor;
        }
    }

    /// <summary>The host's size when the scale is within a pixel of it, so a picture shown at its own size keeps the host's exact cursor.</summary>
    internal static int ScaledWidth(int width, double scale)
    {
        var scaled = (int)Math.Round(width * scale);
        return Math.Abs(scaled - width) <= 1 ? width : Math.Clamp(scaled, 1, MaxSize);
    }

    /// <summary>
    /// The cursor at another size. Colour pixels are averaged over the area each new pixel covers, weighted by how
    /// opaque they are. A monochrome cursor takes the nearest pixel, since its masks can invert the screen.
    /// </summary>
    internal static CursorShape Scale(CursorShape shape, int width, int height)
    {
        int sourceWidth = shape.Width, sourceHeight = shape.Height;
        var monochrome = shape.Color.Length == 0;
        var sourceStride = CursorShape.MaskStride(sourceWidth);
        var stride = CursorShape.MaskStride(width);
        var mask = new byte[stride * CursorShape.MaskRows(height, monochrome)];
        var hotX = (ushort)Math.Clamp((int)Math.Round(shape.HotX * (double)width / sourceWidth), 0, width - 1);
        var hotY = (ushort)Math.Clamp((int)Math.Round(shape.HotY * (double)height / sourceHeight), 0, height - 1);

        if (monochrome)
        {
            // The AND rows, then the XOR rows.
            for (var half = 0; half < 2; half++)
            {
                for (var y = 0; y < height; y++)
                {
                    var sourceRow = (half * sourceHeight) + Nearest(y, height, sourceHeight);
                    for (var x = 0; x < width; x++)
                    {
                        if (Bit(shape.Mask, sourceStride, Nearest(x, width, sourceWidth), sourceRow))
                            SetBit(mask, stride, x, (half * height) + y);
                    }
                }
            }

            return new CursorShape(shape.Id, hotX, hotY, (ushort)width, (ushort)height, mask, []);
        }

        // Without any alpha, the AND mask says which pixels show.
        var hasAlpha = false;
        for (var i = 3; i < sourceWidth * sourceHeight * 4 && !hasAlpha; i += 4)
            hasAlpha = shape.Color[i] != 0;

        var color = new byte[width * height * 4];
        var stepX = (double)sourceWidth / width;
        var stepY = (double)sourceHeight / height;
        for (var y = 0; y < height; y++)
        {
            double top = y * stepY, bottom = top + stepY;
            for (var x = 0; x < width; x++)
            {
                double left = x * stepX, right = left + stepX;
                double area = 0, opacity = 0, blue = 0, green = 0, red = 0;
                for (var sy = (int)top; sy < Math.Min(Math.Ceiling(bottom), sourceHeight); sy++)
                {
                    var coverY = Math.Min(bottom, sy + 1) - Math.Max(top, sy);
                    for (var sx = (int)left; sx < Math.Min(Math.Ceiling(right), sourceWidth); sx++)
                    {
                        var weight = coverY * (Math.Min(right, sx + 1) - Math.Max(left, sx));
                        var pixel = ((sy * sourceWidth) + sx) * 4;
                        var opaque = hasAlpha ? shape.Color[pixel + 3] / 255.0 : Bit(shape.Mask, sourceStride, sx, sy) ? 0 : 1;
                        area += weight;
                        opacity += opaque * weight;
                        blue += shape.Color[pixel] * opaque * weight;
                        green += shape.Color[pixel + 1] * opaque * weight;
                        red += shape.Color[pixel + 2] * opaque * weight;
                    }
                }

                var shown = area > 0 ? opacity / area : 0;
                var target = ((y * width) + x) * 4;
                if (opacity > 0)
                {
                    color[target] = (byte)Math.Round(blue / opacity);
                    color[target + 1] = (byte)Math.Round(green / opacity);
                    color[target + 2] = (byte)Math.Round(red / opacity);
                }

                if (hasAlpha)
                    color[target + 3] = (byte)Math.Round(shown * 255);

                if (hasAlpha ? color[target + 3] == 0 : shown < 0.5)
                    SetBit(mask, stride, x, y);
            }
        }

        return new CursorShape(shape.Id, hotX, hotY, (ushort)width, (ushort)height, mask, color);
    }

    private static int Nearest(int target, int targetSize, int sourceSize) => Math.Min((int)((target + 0.5) * sourceSize / targetSize), sourceSize - 1);

    private static bool Bit(byte[] mask, int stride, int x, int y) => (mask[(y * stride) + (x >> 3)] & (0x80 >> (x & 7))) != 0;

    private static void SetBit(byte[] mask, int stride, int x, int y) => mask[(y * stride) + (x >> 3)] |= (byte)(0x80 >> (x & 7));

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

    /// <summary>Keeps an id's cursors until the cache goes, since a window may still show one.</summary>
    private void Retire(uint id)
    {
        foreach (var key in _cursors.Keys.Where(k => k.Id == id).ToList())
        {
            _retired.Add(_cursors[key]);
            _cursors.Remove(key);
        }
    }

    /// <summary>Forgets every id, as a new connection numbers its cursors from the start again.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _retired.AddRange(_cursors.Values);
            _cursors.Clear();
            _shapes.Clear();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var cursor in _cursors.Values.Concat(_retired))
                PInvoke.DestroyIcon(new HICON(cursor));

            _cursors.Clear();
            _retired.Clear();
            _shapes.Clear();
        }
    }
}
