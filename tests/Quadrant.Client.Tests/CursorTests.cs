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
}
