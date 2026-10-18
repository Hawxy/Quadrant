namespace Quadrant.Display.Tests;

public class DisplayChangeTests
{
    private const string Plug = @"DISPLAY\ABC1234\1&0&UID1";
    private const string Monitor = @"DISPLAY\GSM5B7F\1&0&UID2";
    private const string Panel = @"DISPLAY\SHP1515\1&0&UID3";

    private static readonly DisplayMode Portrait = new(1440, 2560, 143_910);
    private static readonly DisplayChangeOptions Quick = new() { VerifyTimeout = TimeSpan.FromMilliseconds(200), ConfirmTimeout = TimeSpan.FromMilliseconds(200), PollInterval = TimeSpan.FromMilliseconds(10) };

    private readonly FakeEdidStore _store = new();
    private readonly FakeDisplayDriver _driver;
    private readonly DisplayChange _change;

    public DisplayChangeTests()
    {
        _driver = new FakeDisplayDriver(_store);
        _change = new DisplayChange(_store, _driver, options: Quick);
    }

    private static ConfirmChange Answer(bool keep) => _ => Task.FromResult(keep);

    [Test]
    public async Task Keeping_a_confirmed_change_makes_the_display_managed()
    {
        _driver.Add(Plug);
        _driver.Add(Monitor, left: 3840);

        var result = await _change.SetAsync(new DisplayRequest(Plug, Portrait, "Portrait"), RestartScope.Monitor, Answer(true));

        await Assert.That(result.Outcome).IsEqualTo(DisplayChangeOutcome.Kept);
        await Assert.That(_change.IsManaged(Plug)).IsTrue();
        await Assert.That(_store.Pending.Count).IsEqualTo(0);
        var edid = Edid.Parse(_store.Overrides[Plug].Blocks[0]);
        await Assert.That(edid.Identity).IsEqualTo(Edid.Parse(_store.Originals[Plug]).Identity);
        await Assert.That(edid.Name).IsEqualTo("Portrait");
        await Assert.That(_driver.Restarts.Single().Scope).IsEqualTo(RestartScope.Monitor);
    }

    [Test]
    public async Task A_change_no_one_confirms_puts_the_previous_override_back()
    {
        _driver.Add(Plug);
        _driver.Add(Monitor, left: 3840);
        var cru = new EdidOverride(new Dictionary<int, byte[]> { [0] = _store.Originals[Plug] }, Marker: null);
        _store.Overrides[Plug] = cru;

        var result = await _change.SetAsync(new DisplayRequest(Plug, Portrait), RestartScope.Adapter, async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return true;
        });

        await Assert.That(result.Outcome).IsEqualTo(DisplayChangeOutcome.Reverted);
        await Assert.That(_store.Overrides[Plug]).IsSameReferenceAs(cru);
        await Assert.That(_store.Pending.Count).IsEqualTo(0);
        await Assert.That(_driver.Restarts.Count).IsEqualTo(2);
        await Assert.That(_driver.Displays[0].Width).IsEqualTo(3840);
    }

    [Test]
    public async Task A_display_that_does_not_come_back_at_the_mode_is_reverted()
    {
        _driver.Add(Plug);
        _driver.Add(Monitor, left: 3840);
        _driver.IgnoresOverrides.Add(Plug);

        var result = await _change.SetAsync(new DisplayRequest(Plug, Portrait), RestartScope.Monitor, Answer(true));

        await Assert.That(result.Outcome).IsEqualTo(DisplayChangeOutcome.Reverted);
        await Assert.That(result.Message).Contains("did not come back");
        await Assert.That(_store.Overrides.ContainsKey(Plug)).IsFalse();
    }

    [Test]
    public async Task Refuses_built_in_panels()
    {
        _driver.Add(Panel, OutputTechnology.Internal);
        _driver.Add(Plug, left: 3840);

        var result = await _change.SetAsync(new DisplayRequest(Panel, Portrait), RestartScope.Monitor, Answer(true));

        await Assert.That(result.Outcome).IsEqualTo(DisplayChangeOutcome.Refused);
        await Assert.That(_store.Writes).IsEqualTo(0);
    }

    [Test]
    public async Task Refuses_an_unmanaged_display_when_it_is_the_only_screen()
    {
        _driver.Add(Monitor);

        var result = await _change.SetAsync(new DisplayRequest(Monitor, Portrait), RestartScope.Monitor, Answer(true));

        await Assert.That(result.Outcome).IsEqualTo(DisplayChangeOutcome.Refused);
        await Assert.That(result.Message).Contains("another screen");
        await Assert.That(_store.Writes).IsEqualTo(0);
    }

    [Test]
    public async Task Refuses_an_unmanaged_display_with_no_one_to_confirm()
    {
        _driver.Add(Plug);
        _driver.Add(Monitor, left: 3840);

        var result = await _change.SetAsync(new DisplayRequest(Plug, Portrait), RestartScope.Monitor, confirm: null);

        await Assert.That(result.Outcome).IsEqualTo(DisplayChangeOutcome.Refused);
        await Assert.That(_store.Writes).IsEqualTo(0);
    }

    [Test]
    public async Task A_managed_display_changes_without_confirmation_or_another_screen()
    {
        _driver.Add(Plug);
        _store.Overrides[Plug] = EdidOverride.Quadrant(_store.Originals[Plug], "3840x2160@60");

        var result = await _change.SetAsync(new DisplayRequest(Plug, new DisplayMode(3440, 1440, 120_000)), RestartScope.Monitor, confirm: null);

        await Assert.That(result.Outcome).IsEqualTo(DisplayChangeOutcome.Kept);
        await Assert.That(_store.Overrides[Plug].Marker).IsEqualTo("3440x1440@120");
        await Assert.That(_driver.Displays[0].Width).IsEqualTo(3440);
    }

    [Test]
    public async Task The_same_mode_again_writes_nothing()
    {
        _driver.Add(Plug);
        _driver.Add(Monitor, left: 3840);
        await _change.SetAsync(new DisplayRequest(Plug, Portrait), RestartScope.Monitor, Answer(true));
        var writes = _store.Writes;

        var result = await _change.SetAsync(new DisplayRequest(Plug, Portrait), RestartScope.Monitor, Answer(true));

        await Assert.That(result.Outcome).IsEqualTo(DisplayChangeOutcome.Unchanged);
        await Assert.That(_store.Writes).IsEqualTo(writes);
    }

    [Test]
    public async Task Refuses_modes_an_edid_cannot_carry()
    {
        _driver.Add(Plug);
        _driver.Add(Monitor, left: 3840);

        var result = await _change.SetAsync(new DisplayRequest(Plug, new DisplayMode(3440, 1440, 280_000)), RestartScope.Monitor, Answer(true));

        await Assert.That(result.Outcome).IsEqualTo(DisplayChangeOutcome.Refused);
        await Assert.That(_store.Writes).IsEqualTo(0);
    }

    [Test]
    public async Task Refuses_an_edid_made_for_another_monitor()
    {
        _driver.Add(Plug);
        _driver.Add(Monitor, left: 3840);
        var foreign = EdidBuilder.Build(EdidIdentity.Default, "Other", Portrait.Timing());

        var result = await _change.SetEdidAsync(Plug, foreign, RestartScope.Monitor, Answer(true));

        await Assert.That(result.Outcome).IsEqualTo(DisplayChangeOutcome.Refused);
        await Assert.That(result.Message).Contains("ABC1234");
    }

    [Test]
    public async Task Recovers_trials_past_their_deadline_only()
    {
        _driver.Add(Plug);
        _driver.Add(Monitor, left: 3840);
        var trial = EdidOverride.Quadrant(EdidBuilder.Build(Edid.Parse(_store.Originals[Plug]).Identity, "Trial", Portrait.Timing()), "trial");
        _store.Overrides[Plug] = trial;
        _store.Pending[Plug] = new PendingChange(null, DateTimeOffset.UtcNow.AddMinutes(-1));
        _store.Overrides[Monitor] = trial;
        _store.Pending[Monitor] = new PendingChange(null, DateTimeOffset.UtcNow.AddMinutes(5));

        var recovered = _change.RecoverPending(RestartScope.Monitor);

        await Assert.That(string.Join(",", recovered)).IsEqualTo(Plug);
        await Assert.That(_store.Overrides.ContainsKey(Plug)).IsFalse();
        await Assert.That(_store.Overrides.ContainsKey(Monitor)).IsTrue();
        await Assert.That(_store.Pending.ContainsKey(Monitor)).IsTrue();
    }

    [Test]
    public async Task A_change_first_puts_back_a_trial_past_its_deadline()
    {
        _driver.Add(Plug);
        _driver.Add(Monitor, left: 3840);
        await _change.SetAsync(new DisplayRequest(Plug, Portrait), RestartScope.Monitor, Answer(true));
        _store.Pending[Plug] = new PendingChange(_store.Overrides[Plug], DateTimeOffset.UtcNow.AddMinutes(-1));

        var result = await _change.SetAsync(new DisplayRequest(Plug, new DisplayMode(3440, 1440, 120_000)), RestartScope.Monitor, confirm: null);

        await Assert.That(result.Outcome).IsEqualTo(DisplayChangeOutcome.Kept);
        await Assert.That(_store.Pending.Count).IsEqualTo(0);
        await Assert.That(_driver.Displays[0].Width).IsEqualTo(3440);
    }

    [Test]
    public async Task Clearing_returns_a_display_to_its_own_edid()
    {
        _driver.Add(Plug);
        _driver.Add(Monitor, left: 3840);
        await _change.SetAsync(new DisplayRequest(Plug, Portrait), RestartScope.Monitor, Answer(true));

        var result = _change.Clear(Plug, RestartScope.Monitor);

        await Assert.That(result.Outcome).IsEqualTo(DisplayChangeOutcome.Kept);
        await Assert.That(_change.IsManaged(Plug)).IsFalse();
        await Assert.That(_driver.Displays[0].Width).IsEqualTo(3840);
    }
}
