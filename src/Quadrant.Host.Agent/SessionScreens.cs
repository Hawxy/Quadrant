using System.ComponentModel;
using Quadrant.Display;

namespace Quadrant.Host.Agent;

/// <summary>
/// The host's screens across sessions. While a session streams some monitors, those are the whole desktop and the
/// other screens are off; the layout from before comes back when the session ends, or a minute after its client
/// dropped, so a client that reconnects finds its monitors as it left them. The layout from before is kept in
/// <paramref name="stateFile"/> until then, for <see cref="DisplayTakeover.RecoverLeftover"/> after a crash.
/// </summary>
internal sealed class SessionScreens(string stateFile) : IDisposable
{
    private static readonly TimeSpan ReconnectGrace = TimeSpan.FromSeconds(60);

    private readonly Lock _lock = new();
    private DisplayTakeover? _takeover;
    private string? _client;
    private ITimer? _release;

    /// <summary>Restores what a takeover left behind when the agent last stopped without restoring it.</summary>
    public string? RecoverLeftover()
    {
        try
        {
            return DisplayTakeover.RecoverLeftover(stateFile) ? "Turned back on the screens a session left off." : null;
        }
        catch (Win32Exception e)
        {
            return $"Could not turn back on the screens a session left off: {e.Message}";
        }
    }

    /// <summary>
    /// Makes <paramref name="keep"/> (GDI names) the whole desktop, <paramref name="primary"/> at (0,0) and the others
    /// at <paramref name="positions"/> when given. With <paramref name="turnOffOthers"/> false, only arranges them. Returns
    /// why it could not, or null.
    /// </summary>
    public string? Show(string client, IReadOnlyCollection<string> keep, string primary, IReadOnlyDictionary<string, (int Left, int Top)>? positions, bool turnOffOthers)
    {
        lock (_lock)
        {
            _release?.Dispose();
            _release = null;

            // A lingering takeover belongs to the client that dropped; anyone else starts from the layout before it.
            if (_takeover is not null && _client != client)
                ReleaseLocked();

            try
            {
                var layout = TopologyLayout.Arrange(DisplayTopology.Sources(), keep, primary, positions, turnOffOthers);
                if (!turnOffOthers)
                {
                    ReleaseLocked();
                    DisplayTopology.Apply(layout);
                    return null;
                }

                if (_takeover is null)
                    _takeover = DisplayTakeover.Begin(stateFile, layout);
                else
                    DisplayTopology.Apply(layout);

                _client = client;
                return null;
            }
            catch (Exception e) when (e is Win32Exception or ArgumentException)
            {
                return $"Could not turn off the host's other screens: {e.Message}";
            }
        }
    }

    /// <summary>Restores the screens once the reconnect window passes, unless the same client shows them again first.</summary>
    public void ReleaseLater()
    {
        lock (_lock)
        {
            if (_takeover is null)
                return;

            _release?.Dispose();
            _release = TimeProvider.System.CreateTimer(_ => Release(), null, ReconnectGrace, Timeout.InfiniteTimeSpan);
        }
    }

    public void Release()
    {
        lock (_lock)
            ReleaseLocked();
    }

    public void Dispose() => Release();

    private void ReleaseLocked()
    {
        _release?.Dispose();
        _release = null;
        _client = null;
        if (_takeover is not { } takeover)
            return;

        _takeover = null;
        try
        {
            takeover.Dispose();
            Console.WriteLine("Turned the host's other screens back on.");
        }
        catch (Win32Exception e)
        {
            Console.WriteLine($"Could not turn the host's other screens back on: {e.Message}. Win+P brings them back.");
        }
    }
}
