namespace Quadrant.Interop.Tests;

public class InputDesktopTests
{
    [Test]
    public async Task A_thread_moves_to_the_input_desktop_once_and_back_when_done()
    {
        var results = new List<(DesktopSwitch Switch, string Name)>();
        var thread = new Thread(() =>
        {
            using var desktop = new InputDesktop();
            results.Add((desktop.Follow(), desktop.Name));
            results.Add((desktop.Follow(), desktop.Name));
        });
        thread.Start();
        thread.Join();

        // Tests run on the user's desktop, which has input unless the screen is locked.
        await Assert.That(results[0]).IsEqualTo((DesktopSwitch.Switched, "Default"));
        await Assert.That(results[1]).IsEqualTo((DesktopSwitch.Unchanged, "Default"));
    }
}
