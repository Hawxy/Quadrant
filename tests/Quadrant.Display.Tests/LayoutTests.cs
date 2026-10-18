namespace Quadrant.Display.Tests;

public class LayoutTests
{
    private static DisplayTarget Host(string instanceId, int width, int height, uint refresh, OutputTechnology technology = OutputTechnology.DisplayPort) =>
        new(@"\\.\DISPLAY1", "Plug", instanceId, technology, true, width, height, refresh, 0, 0);

    private static readonly ClientScreen Ultrawide = new("Ultrawide", 3440, 1440, 280_000, 0, 0, IsPrimary: true);
    private static readonly ClientScreen Portrait = new("Portrait", 1440, 2560, 143_910, 3440, -555, IsPrimary: false);

    [Test]
    public async Task A_rate_an_edid_cannot_carry_falls_back()
    {
        await Assert.That(DisplayMatcher.ModeFor(Ultrawide)).IsEqualTo(new DisplayMode(3440, 1440, 120_000));
        await Assert.That(DisplayMatcher.ModeFor(Portrait)).IsEqualTo(new DisplayMode(1440, 2560, 143_910));
        await Assert.That(DisplayMatcher.ModeFor(Ultrawide with { RefreshMilliHertz = 240_000 })).IsEqualTo(new DisplayMode(3440, 1440, 120_000));
        await Assert.That(DisplayMatcher.ModeFor(new ClientScreen("Huge", 7680, 4320, 60_000, 0, 0, true))).IsNull();
    }

    [Test]
    public async Task Matches_only_managed_external_displays()
    {
        var plug = Host(@"DISPLAY\A\1", 3840, 2160, 60_000);
        var monitor = Host(@"DISPLAY\B\2", 2560, 1440, 144_000);
        var panel = Host(@"DISPLAY\C\3", 2560, 1600, 120_000, OutputTechnology.Internal);
        HashSet<DisplayTarget> managed = [plug, panel];

        var matches = DisplayMatcher.Match([Ultrawide, Portrait], [plug, monitor, panel], managed.Contains, new Dictionary<string, string>());

        await Assert.That(matches[0].Target).IsEqualTo(plug);
        await Assert.That(matches[0].Mode).IsEqualTo(new DisplayMode(3440, 1440, 120_000));
        await Assert.That(matches[1].Target).IsNull();
        await Assert.That(matches[1].Reason).IsNotNull();
    }

    [Test]
    public async Task Keeps_last_times_pairing_and_prefers_a_display_already_at_the_mode()
    {
        var first = Host(@"DISPLAY\A\1", 3440, 1440, 120_000);
        var second = Host(@"DISPLAY\A\2", 3840, 2160, 60_000);
        var third = Host(@"DISPLAY\A\3", 1440, 2560, 143_909);

        var matches = DisplayMatcher.Match([Ultrawide, Portrait], [first, second, third], _ => true, new Dictionary<string, string> { ["Ultrawide"] = second.InstanceId });

        await Assert.That(matches[0].Target).IsEqualTo(second);
        await Assert.That(matches[1].Target).IsEqualTo(third);
    }

    [Test]
    public async Task Arranges_kept_desktops_around_the_primary_and_turns_off_the_rest()
    {
        SourceRect[] sources = [new(@"\\.\DISPLAY1", 0, 0, 2560, 1440), new(@"\\.\DISPLAY2", 2560, 0, 3440, 1440), new(@"\\.\DISPLAY3", 6000, 0, 1440, 2560)];
        var positions = new Dictionary<string, (int, int)> { [@"\\.\DISPLAY2"] = (0, 0), [@"\\.\DISPLAY3"] = (3440, -555) };

        var layout = TopologyLayout.Arrange(sources, [@"\\.\DISPLAY2", @"\\.\DISPLAY3"], @"\\.\DISPLAY2", positions, turnOffOthers: true);

        await Assert.That(layout.Positions[@"\\.\DISPLAY2"]).IsEqualTo((0, 0));
        await Assert.That(layout.Positions[@"\\.\DISPLAY3"]).IsEqualTo((3440, -555));
        await Assert.That(string.Join(",", layout.TurnedOff)).IsEqualTo(@"\\.\DISPLAY1");
    }

    [Test]
    public async Task Without_turning_off_the_others_go_to_the_right()
    {
        SourceRect[] sources = [new(@"\\.\DISPLAY1", 0, 0, 2560, 1440), new(@"\\.\DISPLAY2", 2560, 0, 3440, 1440)];

        var layout = TopologyLayout.Arrange(sources, [@"\\.\DISPLAY2"], @"\\.\DISPLAY2", positions: null, turnOffOthers: false);

        await Assert.That(layout.Positions[@"\\.\DISPLAY2"]).IsEqualTo((0, 0));
        await Assert.That(layout.Positions[@"\\.\DISPLAY1"]).IsEqualTo((3440, 0));
        await Assert.That(layout.TurnedOff.Count).IsEqualTo(0);
    }
}
