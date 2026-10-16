using Quadrant.Client.Views.Overlay;
using DirectN;

namespace Quadrant.Client.Tests;

/// <summary>The stream overlay's menu and button, driven the way a stream window drives them, at 1280x720 and 100% scale.</summary>
public class OverlayTests
{
    private const uint Up = (uint)VIRTUAL_KEY.VK_UP;
    private const uint Right = (uint)VIRTUAL_KEY.VK_RIGHT;
    private const uint Down = (uint)VIRTUAL_KEY.VK_DOWN;
    private const uint Enter = (uint)VIRTUAL_KEY.VK_RETURN;

    // At 100% the button sits 8 px in from the top-left corner and is 40 px square; the menu opens 4 px below it.
    private const int ButtonCentre = 28;
    private const int MenuX = 60;
    private const int LastItemY = 155;

    [Test]
    public async Task Keyboard_navigation_skips_disabled_items_and_opens_submenus()
    {
        var (overlay, log) = Create();
        overlay.ToggleMenuFromKeyboard();

        overlay.OnKey(Down);
        overlay.OnKey(Right);
        overlay.OnKey(Down);
        overlay.OnKey(Enter);

        // Down from A passes the disabled B.
        await Assert.That(string.Join(",", log)).IsEqualTo("c");
        await Assert.That(overlay.MenuOpen).IsFalse();
    }

    [Test]
    public async Task Up_from_the_first_item_wraps_past_the_separator()
    {
        var (overlay, log) = Create();
        overlay.ToggleMenuFromKeyboard();

        overlay.OnKey(Up);
        overlay.OnKey(Enter);

        await Assert.That(string.Join(",", log)).IsEqualTo("last");
    }

    [Test]
    public async Task A_click_on_the_button_opens_the_menu_and_a_click_outside_closes_it()
    {
        var (overlay, _) = Create();

        await Assert.That(overlay.OnMouseMove(ButtonCentre, ButtonCentre)).IsTrue();
        await Assert.That(overlay.OnLeftDown(ButtonCentre, ButtonCentre)).IsTrue();
        overlay.OnLeftUp(ButtonCentre, ButtonCentre);
        await Assert.That(overlay.MenuOpen).IsTrue();

        // The overlay takes the closing click, so the window sends neither half to the host.
        await Assert.That(overlay.OnLeftDown(900, 600)).IsTrue();
        overlay.OnLeftUp(900, 600);
        await Assert.That(overlay.MenuOpen).IsFalse();
        await Assert.That(overlay.OnLeftDown(900, 600)).IsFalse();
    }

    [Test]
    public async Task A_pointer_that_does_not_move_keeps_the_keyboard_highlight()
    {
        var (overlay, log) = Create();
        overlay.ToggleMenuFromKeyboard();
        overlay.OnMouseMove(MenuX, LastItemY);

        // The keyboard moves on from the item under the pointer; Windows then repeats the pointer's position.
        overlay.OnKey(Down);
        overlay.OnMouseMove(MenuX, LastItemY);
        overlay.OnKey(Enter);

        await Assert.That(string.Join(",", log)).IsEqualTo("first");
    }

    [Test]
    public async Task A_dragged_button_snaps_to_the_nearest_edge_in_every_window()
    {
        var preferences = new OverlayPreferences();
        var (overlay, _) = Create(preferences);
        var (other, _) = Create(preferences);

        overlay.OnLeftDown(ButtonCentre, ButtonCentre);
        overlay.OnMouseMove(640, 500);
        overlay.OnLeftUp(1270, 360);

        // Half way down the right edge, and a drag does not open the menu.
        await Assert.That(overlay.MenuOpen).IsFalse();
        await Assert.That(overlay.WantsCursor(1252, 360)).IsTrue();
        await Assert.That(overlay.WantsCursor(ButtonCentre, ButtonCentre)).IsFalse();
        await Assert.That(other.WantsCursor(1252, 360)).IsTrue();
        await Assert.That(other.TakeRedraw()).IsTrue();
    }

    private static (StreamOverlay Overlay, List<string> Log) Create(OverlayPreferences? preferences = null)
    {
        var log = new List<string>();
        var overlay = new StreamOverlay(
            preferences ?? new OverlayPreferences(),
            () =>
            [
                new MenuItem { Text = "First", Invoke = () => log.Add("first") },
                new MenuItem
                {
                    Text = "Sub",
                    Submenu = () =>
                    [
                        new MenuItem { Text = "A", Invoke = () => log.Add("a") },
                        new MenuItem { Text = "B", Enabled = false },
                        new MenuItem { Text = "C", Invoke = () => log.Add("c") },
                    ],
                },
                MenuItem.Separator(),
                new MenuItem { Text = "Last", Invoke = () => log.Add("last") },
            ],
            () => { });
        overlay.SetClientSize(1280, 720, 1);
        return (overlay, log);
    }
}
