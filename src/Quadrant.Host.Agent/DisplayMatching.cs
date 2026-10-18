using System.Text.Json.Serialization;
using Quadrant.Core.IO;
using Quadrant.Display;
using Quadrant.Protocol;

namespace Quadrant.Host.Agent;

/// <summary>The host display each of a client's monitors had last time, by client certificate and monitor name.</summary>
internal sealed class DisplayPairings
{
    public Dictionary<string, Dictionary<string, string>> Clients { get; set; } = [];

    public static DisplayPairings Load(string path) => JsonFile.Load(path, DisplayPairingsJson.Default.DisplayPairings) ?? new DisplayPairings();

    public void Save(string path) => JsonFile.Save(path, this, DisplayPairingsJson.Default.DisplayPairings);
}

[JsonSerializable(typeof(DisplayPairings))]
internal sealed partial class DisplayPairingsJson : JsonSerializerContext;

/// <summary>The outcome of matching: what to tell the client, and where its monitors now sit on the host's desktop.</summary>
/// <param name="Matches">Each client monitor's host desktop (GDI name), or why it has none.</param>
/// <param name="Positions">The client's positions for the host desktops (GDI names) that mirror its monitors.</param>
/// <param name="Primary">The host desktop that mirrors the client's primary monitor, or null.</param>
/// <param name="Restarted">The GPU restarted, so every device made before is lost.</param>
internal sealed record MatchOutcome(
    IReadOnlyList<(byte ClientIndex, string? SourceName, string? Reason)> Matches, IReadOnlyDictionary<string, (int Left, int Top)> Positions, string? Primary, bool Restarted);

/// <summary>
/// Gives the host's managed displays (dummy plugs) a client's monitor modes, through <see cref="DisplayChange"/> with no
/// one to confirm, so only displays a person already chose for Quadrant change. Writing overrides needs the agent the
/// service starts, which runs as SYSTEM.
/// </summary>
internal static class DisplayMatching
{
    private const string NeedsService = "Matching monitors needs the Quadrant service on the host.";

    public static async Task<MatchOutcome> MatchAsync(IReadOnlyList<ClientDisplay> displays, string clientFingerprint, string pairingsFile, CancellationToken cancellationToken)
    {
        if (!ServeOptions.IsSystem)
            return Unmatched(displays, NeedsService);

        var screens = displays.Select(d => new ClientScreen(d.Name, (int)d.Width, (int)d.Height, d.RefreshMilliHertz, d.Left, d.Top, d.IsPrimary)).ToList();
        var store = new RegistryEdidStore();
        var driver = new WindowsDisplays();
        var change = new DisplayChange(store, driver);
        var pairings = DisplayPairings.Load(pairingsFile);
        var previous = pairings.Clients.GetValueOrDefault(clientFingerprint) ?? [];
        var matches = DisplayMatcher.Match(screens, driver.Targets(activeOnly: false), t => change.IsManaged(t.InstanceId), previous);
        var requests = matches.Where(m => m.Target is not null).Select(m => new DisplayRequest(m.Target!.InstanceId, m.Mode!.Value, screens[m.ClientIndex].Name)).ToList();
        if (requests.Count == 0)
            return Unmatched(displays, matches.Select(m => m.Reason).FirstOrDefault(r => r is not null) ?? "The host has no displays that Quadrant manages.");

        var result = await change.SetAsync(requests, RestartScope.Adapter, confirm: null, cancellationToken);
        Console.WriteLine($"Matching the client's monitors: {result.Outcome}, {result.Message}");
        if (!result.Succeeded)
            return Unmatched(displays, result.Message) with { Restarted = result.Outcome == DisplayChangeOutcome.Reverted };

        var paired = previous.ToDictionary();
        var active = driver.Targets(activeOnly: true);
        var list = new List<(byte, string?, string?)>(matches.Count);
        var positions = new Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);
        string? primary = null;
        foreach (var match in matches)
        {
            var screen = screens[match.ClientIndex];
            var source = match.Target is { } target ? active.FirstOrDefault(t => t.InstanceId == target.InstanceId)?.SourceName : null;
            list.Add(((byte)match.ClientIndex, source, source is null ? match.Reason ?? "The display did not come back." : null));
            if (source is null)
                continue;

            paired[screen.Name] = match.Target!.InstanceId;
            positions[source] = (screen.Left, screen.Top);
            if (screen.IsPrimary)
                primary = source;
        }

        pairings.Clients[clientFingerprint] = paired;
        pairings.Save(pairingsFile);
        return new MatchOutcome(list, positions, primary ?? positions.Keys.FirstOrDefault(), Restarted: result.Outcome == DisplayChangeOutcome.Kept);
    }

    private static MatchOutcome Unmatched(IReadOnlyList<ClientDisplay> displays, string reason) =>
        new([.. displays.Select((_, i) => ((byte)i, (string?)null, (string?)reason))], new Dictionary<string, (int, int)>(), null, Restarted: false);
}
