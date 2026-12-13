using System.Text;
using Quadrant.Input;

namespace Quadrant.Client.Tests;

public class ClipboardTests
{
    [Test]
    public async Task Text_read_from_the_clipboard_stops_after_its_null()
    {
        byte[] memory = [.. Encoding.Unicode.GetBytes("hi\0"), 0xAB, 0xCD, 0xEF];
        await Assert.That(SharedClipboard.TextLength(memory)).IsEqualTo(6);
        await Assert.That(SharedClipboard.TextLength(Encoding.Unicode.GetBytes("hi").Append((byte)1).ToArray())).IsEqualTo(4);
    }

    [Test]
    public async Task Text_put_on_the_clipboard_ends_in_one_null()
    {
        var unterminated = SharedClipboard.TerminatedText(Encoding.Unicode.GetBytes("hi"));
        var terminated = SharedClipboard.TerminatedText(Encoding.Unicode.GetBytes("hi\0more\0"));
        await Assert.That(Encoding.Unicode.GetString(unterminated)).IsEqualTo("hi\0");
        await Assert.That(Encoding.Unicode.GetString(terminated)).IsEqualTo("hi\0");
        await Assert.That(SharedClipboard.TerminatedText([]).Length).IsEqualTo(2);
    }
}
