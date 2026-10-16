using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Interop;

namespace Quadrant.Client.Views.Overlay;

internal enum TextStyle
{
    Body,

    /// <summary>Shortcut hints, right-aligned.</summary>
    Hint,

    /// <summary>Segoe Fluent Icons glyphs, centred.</summary>
    Icon,

    /// <summary>The metrics bar and notices: fixed-width digits, centred.</summary>
    Metrics,
}

/// <summary>
/// Text formats shared by every stream window. The DirectWrite factory is the shared, thread-safe one, and a format
/// does not change once made, so window threads measure with the same formats render threads draw with.
/// </summary>
internal static unsafe class OverlayText
{
    private static readonly Lock s_lock = new();
    private static readonly Dictionary<(TextStyle Style, float Scale), IComObject<IDWriteTextFormat>> s_formats = [];
    private static IComObject<IDWriteFactory>? s_factory;

    public static IDWriteTextFormat Format(TextStyle style, float scale)
    {
        lock (s_lock)
        {
            if (s_formats.TryGetValue((style, scale), out var format))
                return format.Object;

            var (family, size) = style switch
            {
                TextStyle.Icon => ("Segoe Fluent Icons", 16f),
                TextStyle.Hint => ("Segoe UI", 12f),
                TextStyle.Metrics => ("Cascadia Mono", 12f),
                _ => ("Segoe UI", 14f),
            };

            IDWriteTextFormat created;
            fixed (char* name = family)
            fixed (char* locale = "en-us")
            {
                Factory().CreateTextFormat(
                    new PWSTR((nint)name), null!, DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_NORMAL, DWRITE_FONT_STYLE.DWRITE_FONT_STYLE_NORMAL, DWRITE_FONT_STRETCH.DWRITE_FONT_STRETCH_NORMAL,
                    size * scale, new PWSTR((nint)locale), out created).ThrowOnError();
            }

            created.SetWordWrapping(DWRITE_WORD_WRAPPING.DWRITE_WORD_WRAPPING_NO_WRAP).ThrowOnError();
            created.SetParagraphAlignment(DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_CENTER).ThrowOnError();
            created.SetTextAlignment(style switch
            {
                TextStyle.Hint => DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_TRAILING,
                TextStyle.Icon or TextStyle.Metrics => DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_CENTER,
                _ => DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING,
            }).ThrowOnError();
            format = new ComObject<IDWriteTextFormat>(created);
            s_formats[(style, scale)] = format;
            return format.Object;
        }
    }

    /// <summary>The width <paramref name="text"/> takes on one line, in pixels.</summary>
    public static float Measure(string text, TextStyle style, float scale)
    {
        if (text.Length == 0)
            return 0;

        var format = Format(style, scale);
        IDWriteTextLayout layout;
        fixed (char* chars = text)
        {
            lock (s_lock)
                Factory().CreateTextLayout(new PWSTR((nint)chars), (uint)text.Length, format, 100_000, 1_000, out layout).ThrowOnError();
        }

        using var owned = new ComObject<IDWriteTextLayout>(layout);
        owned.Object.GetMetrics(out var metrics).ThrowOnError();
        return metrics.widthIncludingTrailingWhitespace;
    }

    private static IDWriteFactory Factory()
    {
        if (s_factory is null)
        {
            Functions.DWriteCreateFactory(DWRITE_FACTORY_TYPE.DWRITE_FACTORY_TYPE_SHARED, typeof(IDWriteFactory).GUID, out var pointer).ThrowOnError();
            s_factory = ComInterop.Wrap<IDWriteFactory>(pointer);
        }

        return s_factory.Object;
    }
}
