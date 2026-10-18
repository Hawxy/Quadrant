namespace Quadrant.Display.Tests;

public class EdidTests
{
    // The sample EDID in Microsoft's monsamp.inf ("Using an INF File to Override EDIDs").
    private static readonly byte[] MicrosoftSample = Convert.FromHexString(
        "00FFFFFFFFFFFF0035EE3412010000000A0E010368221B78EAAEA5A6544C9926145054A54B00714F8180A94001010101010101010101" +
        "302A009851002A4030701300520E1100001E000000FF004142303030303030303030310A000000FC004D5320313233340A0A0A0A0A0A" +
        "000000FD00384C1F5012000A20202020202000DB");

    [Test]
    public async Task Cvt_rb2_matches_the_dummy_plug_modes()
    {
        var ultrawide = CvtTiming.ReducedBlankingV2(3440, 1440, 120);
        await Assert.That(ultrawide.HorizontalTotal).IsEqualTo(3520);
        await Assert.That(ultrawide.VerticalTotal).IsEqualTo(1525);
        await Assert.That(ultrawide.PixelClockKHz).IsEqualTo(644_160);
        await Assert.That(ultrawide.RefreshMilliHertz).IsEqualTo(120_000u);

        var portrait = CvtTiming.ReducedBlankingV2(1440, 2560, 143.91);
        await Assert.That(portrait.HorizontalTotal).IsEqualTo(1520);
        await Assert.That(portrait.VerticalTotal).IsEqualTo(2742);
        await Assert.That(portrait.PixelClockKHz).IsEqualTo(599_790);
        await Assert.That(new DisplayMode(1440, 2560, 143_910).IsRunBy(1440, 2560, portrait.RefreshMilliHertz)).IsTrue();

        // Reduced blanking v2: 80 pixels of horizontal blank, and the vertical blank's spare lines in the back porch.
        await Assert.That((ultrawide.HorizontalFrontPorch, ultrawide.HorizontalSync, ultrawide.VerticalFrontPorch, ultrawide.VerticalSync)).IsEqualTo((8, 32, 1, 8));
        await Assert.That(ultrawide.HorizontalSyncPositive && !ultrawide.VerticalSyncPositive).IsTrue();
    }

    [Test]
    public async Task Parses_microsofts_sample()
    {
        var edid = Edid.Parse(MicrosoftSample);
        await Assert.That(edid.Identity.HardwareId).IsEqualTo("MON1234");
        await Assert.That(edid.Name).IsEqualTo("MS 1234");
        await Assert.That(edid.SerialText).IsEqualTo("AB0000000001");
        await Assert.That(edid.RangeLimits).IsEqualTo(new EdidRangeLimits(56, 76, 31, 80, 180));
        await Assert.That(edid.Preferred!.Value.HorizontalActive).IsEqualTo(1280);
        await Assert.That(edid.Preferred!.Value.VerticalActive).IsEqualTo(1024);
        await Assert.That(edid.Preferred!.Value.PixelClockKHz).IsEqualTo(108_000);
        await Assert.That((edid.Version, edid.Revision, edid.Extensions)).IsEqualTo(((byte)1, (byte)3, 0));
    }

    [Test]
    public async Task Rejects_a_bad_checksum_or_header()
    {
        var broken = (byte[])MicrosoftSample.Clone();
        broken[60] ^= 1;
        await Assert.That(() => Edid.Parse(broken)).Throws<InvalidDataException>();
        await Assert.That(() => Edid.Parse(new byte[128])).Throws<InvalidDataException>();
    }

    [Test]
    public async Task Built_edid_reads_back_with_the_identity_timing_and_name()
    {
        var identity = Edid.Parse(MicrosoftSample).Identity;
        var timing = CvtTiming.ReducedBlankingV2(1440, 2560, 143.91);
        var block = EdidBuilder.Build(identity, "Portrait", timing);

        var edid = Edid.Parse(block);
        await Assert.That(block.Length).IsEqualTo(128);
        await Assert.That(edid.Identity).IsEqualTo(identity);
        await Assert.That(edid.Preferred).IsEqualTo(timing);
        await Assert.That(edid.Timings.Count).IsEqualTo(1);
        await Assert.That(edid.Name).IsEqualTo("Portrait");
        await Assert.That((edid.Version, edid.Revision, edid.Extensions)).IsEqualTo(((byte)1, (byte)4, 0));
        await Assert.That(edid.RangeLimits!.Value.MaxVerticalHz).IsGreaterThanOrEqualTo(144);
        await Assert.That(edid.RangeLimits!.Value.MaxPixelClockMHz).IsGreaterThanOrEqualTo(600);
    }

    [Test]
    public async Task Range_limits_above_255_use_the_offset_flags()
    {
        var timing = CvtTiming.ReducedBlankingV2(1280, 720, 400);
        var edid = Edid.Parse(EdidBuilder.Build(EdidIdentity.Default, "Fast", timing));
        await Assert.That(edid.RangeLimits!.Value.MaxVerticalHz).IsEqualTo(401);
        await Assert.That(edid.RangeLimits!.Value.MaxHorizontalKHz).IsGreaterThan(255);
    }

    [Test]
    public async Task Refuses_what_a_descriptor_cannot_hold()
    {
        var tooFast = CvtTiming.ReducedBlankingV2(3440, 1440, 175);
        await Assert.That(tooFast.PixelClockKHz).IsGreaterThan(DetailedTiming.MaxPixelClockKHz);
        await Assert.That(() => EdidBuilder.Build(EdidIdentity.Default, "Ultrawide", tooFast)).Throws<ArgumentException>();
        await Assert.That(() => EdidBuilder.Build(EdidIdentity.Default, "A name too long", CvtTiming.ReducedBlankingV2(1920, 1080, 60))).Throws<ArgumentException>();
    }

    [Test]
    public async Task Modes_parse_and_check_their_limits()
    {
        await Assert.That(DisplayMode.TryParse("1440x2560@143.91", out var portrait)).IsTrue();
        await Assert.That(portrait).IsEqualTo(new DisplayMode(1440, 2560, 143_910));
        await Assert.That(portrait.ToString()).IsEqualTo("1440x2560@143.91");
        await Assert.That(portrait.Problem()).IsNull();
        await Assert.That(DisplayMode.TryParse("3440x1440", out _)).IsFalse();
        await Assert.That(new DisplayMode(3440, 1440, 280_000).Problem()).Contains("655.35 MHz");
        await Assert.That(new DisplayMode(320, 240, 60_000).Problem()).IsNotNull();
        await Assert.That(new DisplayMode(1920, 1080, 600_000).Problem()).IsNotNull();
    }

    [Test]
    public async Task Names_are_cut_to_what_an_edid_holds()
    {
        await Assert.That(EdidBuilder.CleanName(" Écran Portrait 27\" ")).IsEqualTo("cran Portrait");
        await Assert.That(EdidBuilder.CleanName("ÉÉ")).IsNull();
        await Assert.That(EdidBuilder.CleanName(null)).IsNull();
    }

    [Test]
    public async Task Command_lines_quote_as_the_c_runtime_splits()
    {
        var line = DisplayCommandLine.Join(["display", "set", @"DISPLAY\ABC\1&0", "--name", @"My ""big"" one\", ""]);
        await Assert.That(line).IsEqualTo(@"display set DISPLAY\ABC\1&0 --name ""My \""big\"" one\\"" """"");
    }

    [Test]
    public async Task Device_paths_become_instance_ids()
    {
        var id = DisplayTarget.InstanceIdOf(@"\\?\DISPLAY#GSM5B7F#5&1a2b3c&0&UID4352#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}");
        await Assert.That(id).IsEqualTo(@"DISPLAY\GSM5B7F\5&1a2b3c&0&UID4352");
    }
}
