using Quadrant.Display;
using Quadrant.Transport.Hosting;

namespace Quadrant.Client;

internal enum HostingState
{
    Off,

    /// <summary>The agent has not reported in yet.</summary>
    Starting,

    Running,

    /// <summary>An agent this app cannot see into is running: one started by hand with another data directory.</summary>
    Elsewhere,

    /// <summary>The host cannot be steered now; <see cref="HostView.Detail"/> says why.</summary>
    Unavailable,
}

/// <summary>What the Share this PC page shows.</summary>
/// <param name="Status">The running agent's status, once it has reported in.</param>
/// <param name="Failure">Why the host stopped on its own, reported once.</param>
/// <param name="Detail">Replaces the usual description of <paramref name="State"/>.</param>
/// <param name="Preferences">What the person at this PC chose for sessions, when the host could be asked.</param>
internal sealed record HostView(HostingState State, HostStatus? Status, string? Failure = null, string? Detail = null, HostPreferences? Preferences = null);

/// <summary>What shares this PC: the agent this app starts (<see cref="LocalAgent"/>) or the Quadrant service (<see cref="ServiceHost"/>).</summary>
internal interface IHostControl
{
    /// <summary>Shares this PC while the app is closed, and at UAC prompts and the lock screen.</summary>
    bool IsService { get; }

    /// <summary>Picks up where the app left off when it opens.</summary>
    void Resume();

    /// <summary>The host's state now. Slow work runs off the calling thread.</summary>
    Task<HostView> CheckAsync();

    Task SetHostingAsync(bool hosting);

    /// <summary>Opens pairing with a new PIN, which then shows in the status.</summary>
    Task AllowPairingAsync();

    Task SetPreferencesAsync(HostPreferences preferences);

    /// <summary>
    /// Gives a display a mode through an EDID override, as an administrator, with <see cref="DisplayChange"/>'s rules.
    /// <paramref name="confirm"/> is asked once the display runs the mode, if Quadrant does not manage it yet. Null
    /// when the user declined the UAC prompt.
    /// </summary>
    Task<DisplayChangeResult?> SetDisplayAsync(string instanceId, DisplayMode mode, string? name, ConfirmChange confirm);

    /// <summary>Removes a display's override, so it runs on its own EDID; null when the user declined the UAC prompt.</summary>
    Task<DisplayChangeResult?> ClearDisplayAsync(string instanceId);

    /// <summary>Stops what lives only as long as the app.</summary>
    void Close();
}
