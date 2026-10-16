using Quadrant.Client.Video;

namespace Quadrant.Client.Tests;

public class StreamLayoutTests
{
    [Test]
    public async Task A_wide_picture_in_a_tall_window_is_letterboxed_top_and_bottom()
    {
        var (left, top, width, height) = StreamLayout.Fit(1000, 1000, 3440, 1440);

        await Assert.That((left, width)).IsEqualTo((0, 1000));
        await Assert.That(height).IsEqualTo(418);
        await Assert.That(top).IsEqualTo(291);
    }

    [Test]
    public async Task Window_points_map_to_picture_pixels_and_clamp_to_the_picture()
    {
        // A 1440x2560 picture in a 1000x1000 window is 562 wide, starting at x = 219.
        await Assert.That(StreamLayout.ToVideo(219, 0, 1000, 1000, 1440, 2560)).IsEqualTo((0, 0));
        await Assert.That(StreamLayout.ToVideo(500, 500, 1000, 1000, 1440, 2560)).IsEqualTo((720, 1280));
        await Assert.That(StreamLayout.ToVideo(0, 999, 1000, 1000, 1440, 2560)).IsEqualTo((0, 2557));
        await Assert.That(StreamLayout.ToVideo(5000, -50, 1000, 1000, 1440, 2560)).IsEqualTo((1439, 0));
    }
}
