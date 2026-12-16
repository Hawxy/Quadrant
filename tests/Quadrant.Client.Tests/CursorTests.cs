using Quadrant.Client.Views;
using Quadrant.Input;
using Quadrant.Protocol;

namespace Quadrant.Client.Tests;

public class CursorTests
{
    [Test]
    public async Task The_current_cursor_is_read_once_and_then_only_on_change()
    {
        var watcher = new CursorWatcher();
        var changed = watcher.Poll(out var shape, out var state);
        Skip.When(shape is null, "No cursor to read in this session.");

        await Assert.That(changed).IsTrue();
        await Assert.That(state.Id).IsEqualTo(shape!.Id);
        await Assert.That(shape.Mask.Length).IsEqualTo(CursorShape.MaskStride(shape.Width) * CursorShape.MaskRows(shape.Height, shape.Color.Length == 0));
        await Assert.That(shape.Color.Length is 0 || shape.Color.Length == shape.Width * shape.Height * 4).IsTrue();

        // Unless the cursor changed in between, the second poll reports nothing new.
        var again = watcher.Poll(out var second, out var secondState);
        await Assert.That(second).IsNull();
        await Assert.That(again).IsEqualTo(secondState != state);
    }

    [Test]
    public async Task A_cursor_shrinks_with_the_picture_and_keeps_its_hotspot_and_edges()
    {
        // 4x4: the left half opaque white, the right half transparent.
        var color = new byte[4 * 4 * 4];
        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 2; x++)
                color.AsSpan(((y * 4) + x) * 4, 4).Fill(255);
        }

        var shape = new CursorShape(1, 2, 2, 4, 4, new byte[CursorShape.MaskStride(4) * 4], color);
        var half = CursorCache.Scale(shape, 2, 2);

        await Assert.That((half.Width, half.Height, half.HotX, half.HotY)).IsEqualTo(((ushort)2, (ushort)2, (ushort)1, (ushort)1));
        await Assert.That(half.Color[3]).IsEqualTo((byte)255);
        await Assert.That(half.Color[7]).IsEqualTo((byte)0);
        await Assert.That(half.Color[0]).IsEqualTo((byte)255);
    }

    [Test]
    public async Task A_monochrome_cursor_becomes_colour_with_inverting_pixels_outlined()
    {
        // 4x1. AND mask: 0, 0, 1, 1. XOR mask: 0, 1, 1, 0. So black, white, invert, transparent.
        var stride = CursorShape.MaskStride(4);
        var mask = new byte[stride * 2];
        mask[0] = 0x30;
        mask[stride] = 0x60;
        var shape = new CursorShape(1, 2, 0, 4, 1, mask, []);

        var color = CursorCache.ToArgb(shape);

        await Assert.That((color.Width, color.Height, color.HotX, color.HotY)).IsEqualTo(((ushort)4, (ushort)1, (ushort)2, (ushort)0));
        await Assert.That(color.Mask.Length).IsEqualTo(stride);
        await Assert.That(color.Color.Length).IsEqualTo(4 * 4);

        // Black, white, black for the inverting pixel, then white where the transparent pixel borders it.
        await Assert.That(Convert.ToHexString(color.Color)).IsEqualTo("000000FF" + "FFFFFFFF" + "000000FF" + "FFFFFFFF");
        await Assert.That(color.Mask[0]).IsEqualTo((byte)0);
    }

    [Test]
    public async Task A_monochrome_pixel_away_from_inverting_ones_stays_transparent()
    {
        // 3x1, all transparent except an inverting pixel on the left.
        var stride = CursorShape.MaskStride(3);
        var mask = new byte[stride * 2];
        mask[0] = 0xE0;
        mask[stride] = 0x80;

        var color = CursorCache.ToArgb(new CursorShape(1, 0, 0, 3, 1, mask, []));

        await Assert.That(color.Color[11]).IsEqualTo((byte)0);
        await Assert.That(color.Mask[0]).IsEqualTo((byte)0x20);
    }

    [Test]
    public async Task A_colour_cursor_without_alpha_shows_its_colours_and_outlines_inverting_pixels()
    {
        // 4x1 colour, no alpha. AND mask: 0, 1, 1, 1. Colour: red, white (inverts), black (transparent), black.
        var stride = CursorShape.MaskStride(4);
        var mask = new byte[stride];
        mask[0] = 0x70;
        byte[] pixels = [0, 0, 255, 0, 255, 255, 255, 0, 0, 0, 0, 0, 0, 0, 0, 0];

        var color = CursorCache.ToArgb(new CursorShape(1, 0, 0, 4, 1, mask, pixels));

        await Assert.That(Convert.ToHexString(color.Color)).IsEqualTo("0000FFFF" + "000000FF" + "FFFFFFFF" + "00000000");
        await Assert.That(color.Mask[0]).IsEqualTo((byte)0x10);
    }

    [Test]
    public async Task A_monochrome_cursor_is_made_at_any_size()
    {
        using var cache = new CursorCache();
        var mask = new byte[CursorShape.MaskStride(32) * 64];
        mask.AsSpan(0, mask.Length / 2).Fill(0xFF);
        mask[(mask.Length / 2) + 10] = 0x18;
        cache.Add(new CursorShape(1, 8, 9, 32, 32, mask, []));

        await Assert.That(cache.Get(1, 1)).IsNotEqualTo(0);
        await Assert.That(cache.Get(1, 1.5)).IsNotEqualTo(0);
    }

    [Test]
    public async Task Each_size_of_a_cursor_is_made_once()
    {
        using var cache = new CursorCache();
        await Assert.That(cache.Get(1, 1)).IsEqualTo(0);

        var shape = new CursorShape(1, 0, 0, 32, 32, new byte[CursorShape.MaskStride(32) * 32], new byte[32 * 32 * 4]);
        cache.Add(shape);
        var full = cache.Get(1, 1);
        await Assert.That(full).IsNotEqualTo(0);
        await Assert.That(cache.Get(1, 1.02)).IsEqualTo(full);
        await Assert.That(cache.Get(1, 0.5)).IsNotEqualTo(full);
        await Assert.That(cache.Get(1, 0.5)).IsEqualTo(cache.Get(1, 0.51));
        await Assert.That(CursorCache.ScaledWidth(64, 0.5)).IsEqualTo(32);
        await Assert.That(CursorCache.ScaledWidth(64, 10)).IsEqualTo(256);
    }
}
