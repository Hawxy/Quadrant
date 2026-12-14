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
    public async Task A_monochrome_cursor_grows_by_repeating_pixels_in_both_masks()
    {
        // 2x2 AND mask then XOR mask: only the top-left pixel is set in each.
        var stride = CursorShape.MaskStride(2);
        var mask = new byte[stride * 4];
        mask[0] = 0x80;
        mask[2 * stride] = 0x80;
        var shape = new CursorShape(1, 0, 0, 2, 2, mask, []);

        var doubled = CursorCache.Scale(shape, 4, 4);

        var doubledStride = CursorShape.MaskStride(4);
        await Assert.That(doubled.Mask.Length).IsEqualTo(doubledStride * 8);
        await Assert.That(doubled.Mask[0]).IsEqualTo((byte)0xC0);
        await Assert.That(doubled.Mask[doubledStride]).IsEqualTo((byte)0xC0);
        await Assert.That(doubled.Mask[2 * doubledStride]).IsEqualTo((byte)0);
        await Assert.That(doubled.Mask[4 * doubledStride]).IsEqualTo((byte)0xC0);
        await Assert.That(doubled.Mask[6 * doubledStride]).IsEqualTo((byte)0);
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
