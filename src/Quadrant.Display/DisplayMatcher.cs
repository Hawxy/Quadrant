namespace Quadrant.Display;

/// <summary>A monitor on the PC that connects, as its desktop shows it: a portrait monitor is taller than wide.</summary>
public sealed record ClientScreen(string Name, int Width, int Height, uint RefreshMilliHertz, int Left, int Top, bool IsPrimary)
{
    public double PixelRate => (double)Width * Height * RefreshMilliHertz;
}

/// <summary>The host display chosen for a client monitor and the mode it gets, or why there is none.</summary>
public sealed record ScreenMatch(int ClientIndex, DisplayTarget? Target, DisplayMode? Mode, string? Reason);

/// <summary>Chooses which of the host's managed displays mirrors each client monitor, and at what mode.</summary>
public static class DisplayMatcher
{
    private static readonly uint[] FallbackRates = [144_000, 120_000, 100_000, 60_000];

    /// <summary>
    /// The client monitor's size at its own refresh rate when an EDID can carry it, otherwise at the highest of half
    /// its rate, 144, 120, 100 and 60 Hz that can (280 Hz becomes 120); null when none can.
    /// </summary>
    public static DisplayMode? ModeFor(ClientScreen screen)
    {
        var own = new DisplayMode(screen.Width, screen.Height, screen.RefreshMilliHertz);
        if (own.Problem() is null)
            return own;

        foreach (var rate in FallbackRates.Prepend(screen.RefreshMilliHertz / 2).Where(r => r < screen.RefreshMilliHertz).OrderDescending())
        {
            var mode = own with { RefreshMilliHertz = rate };
            if (mode.Problem() is null)
                return mode;
        }

        return null;
    }

    /// <summary>
    /// Pairs client monitors with host displays that are external, on and managed. A client monitor keeps the host
    /// display it had last time (<paramref name="previous"/>, by client monitor name); the rest go largest pixel rate
    /// first, each to a display already at its mode if there is one (no restart), else to the largest free display.
    /// </summary>
    public static IReadOnlyList<ScreenMatch> Match(
        IReadOnlyList<ClientScreen> client, IReadOnlyList<DisplayTarget> host, Func<DisplayTarget, bool> managed, IReadOnlyDictionary<string, string> previous)
    {
        var free = host.Where(t => t.IsExternal && t.Active && managed(t)).ToList();
        var matches = new ScreenMatch?[client.Count];
        var modes = new DisplayMode?[client.Count];
        for (var i = 0; i < client.Count; i++)
        {
            modes[i] = ModeFor(client[i]);
            if (modes[i] is null)
                matches[i] = new ScreenMatch(i, null, null, $"{client[i].Width}x{client[i].Height} is beyond what an EDID override can give a display.");
        }

        for (var i = 0; i < client.Count; i++)
        {
            if (matches[i] is null && previous.TryGetValue(client[i].Name, out var instanceId) &&
                free.FirstOrDefault(t => string.Equals(t.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)) is { } kept)
            {
                free.Remove(kept);
                matches[i] = new ScreenMatch(i, kept, modes[i], null);
            }
        }

        foreach (var i in Enumerable.Range(0, client.Count).Where(i => matches[i] is null).OrderByDescending(i => client[i].PixelRate))
        {
            var mode = modes[i]!.Value;
            var target = free.FirstOrDefault(t => mode.IsRunBy(t.Width, t.Height, t.RefreshMilliHertz))
                ?? free.OrderByDescending(t => (double)t.Width * t.Height * t.RefreshMilliHertz).FirstOrDefault();
            if (target is null)
            {
                matches[i] = new ScreenMatch(i, null, null, "The host has no more displays that Quadrant manages.");
                continue;
            }

            free.Remove(target);
            matches[i] = new ScreenMatch(i, target, mode, null);
        }

        return matches!;
    }
}
