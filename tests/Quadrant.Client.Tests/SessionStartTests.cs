using Quadrant.Protocol;
using Quadrant.Transport.Control;

namespace Quadrant.Client.Tests;

public class SessionStartTests
{
    [Test]
    public async Task The_host_may_list_its_monitors_and_send_a_notice_before_the_session_starts()
    {
        var arranged = new MonitorList([new MonitorInfo("0:1", @"\\.\DISPLAY2", 1440, 2560, 143_910, true)]);
        await using var control = await ChannelWithAsync(
            arranged, new Notice("The other screens could not be turned off."), new SessionStarted(47601, new byte[32], new byte[32], ShareClipboard: false));
        MonitorList? listed = null;
        string? noticed = null;

        var started = await RemoteSession.AwaitSessionStartedAsync(control, list => listed = list, message => noticed = message, CancellationToken.None);

        await Assert.That(started.MediaPort).IsEqualTo((ushort)47601);
        await Assert.That(listed!.Monitors[0]).IsEqualTo(arranged.Monitors[0]);
        await Assert.That(noticed).IsEqualTo("The other screens could not be turned off.");
    }

    [Test]
    public async Task The_host_ending_the_session_before_it_starts_says_why()
    {
        await using var control = await ChannelWithAsync(new ErrorMessage("No monitors."));
        await Assert.That(async () => await RemoteSession.AwaitSessionStartedAsync(control, _ => { }, _ => { }, CancellationToken.None))
            .Throws<ControlProtocolException>().WithMessage("No monitors.");
    }

    /// <summary>A channel that receives the given messages, as the host sent them.</summary>
    private static async Task<ControlChannel> ChannelWithAsync(params ControlMessage[] messages)
    {
        var sent = new MemoryStream();
        var host = new ControlChannel(sent);
        foreach (var message in messages)
            await host.SendAsync(message);

        return new ControlChannel(new MemoryStream(sent.ToArray()));
    }
}
