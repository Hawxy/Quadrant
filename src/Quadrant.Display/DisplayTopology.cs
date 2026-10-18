using System.ComponentModel;
using System.Text.Json.Serialization;
using Quadrant.Core.IO;
using Windows.Win32.Devices.Display;

namespace Quadrant.Display;

/// <summary>One desktop (GPU source) as the layout sees it, by its GDI name.</summary>
public readonly record struct SourceRect(string Name, int Left, int Top, int Width, int Height);

/// <summary>Where each desktop that stays on goes, and which ones turn off.</summary>
public sealed record TopologyLayout(IReadOnlyDictionary<string, (int Left, int Top)> Positions, IReadOnlySet<string> TurnedOff)
{
    /// <summary>
    /// Arranges the desktops to keep with <paramref name="primary"/> at (0,0): at <paramref name="positions"/> when given
    /// (another PC's layout, in its own coordinates), otherwise where they are now. The other desktops turn off, or
    /// with <paramref name="turnOffOthers"/> false, keep their arrangement to the right of the kept ones.
    /// </summary>
    public static TopologyLayout Arrange(
        IReadOnlyList<SourceRect> sources, IReadOnlyCollection<string> keep, string primary, IReadOnlyDictionary<string, (int Left, int Top)>? positions, bool turnOffOthers)
    {
        var kept = sources.Where(s => keep.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        var origin = kept.FirstOrDefault(s => string.Equals(s.Name, primary, StringComparison.OrdinalIgnoreCase));
        if (origin.Name is null)
            throw new ArgumentException($"The primary {primary} is not among the desktops to keep.", nameof(primary));

        (int Left, int Top) At(SourceRect s) => positions is not null && positions.TryGetValue(s.Name, out var p) ? p : (s.Left, s.Top);

        var (originLeft, originTop) = At(origin);
        var placed = new Dictionary<string, (int Left, int Top)>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in kept)
        {
            var (left, top) = At(s);
            placed[s.Name] = (left - originLeft, top - originTop);
        }

        var others = sources.Where(s => !placed.ContainsKey(s.Name)).ToList();
        if (turnOffOthers || others.Count == 0)
            return new TopologyLayout(placed, others.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase));

        var right = kept.Max(s => placed[s.Name].Left + s.Width);
        var keptTop = kept.Min(s => placed[s.Name].Top);
        var othersLeft = others.Min(s => s.Left);
        var othersTop = others.Min(s => s.Top);
        foreach (var s in others)
            placed[s.Name] = (right + s.Left - othersLeft, keptTop + s.Top - othersTop);

        return new TopologyLayout(placed, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }
}

/// <summary>A display configuration as Windows reported it, to put back later.</summary>
public sealed record SavedTopology(byte[] Paths, byte[] Modes);

/// <summary>Which desktops are on and where, through SetDisplayConfig. Needs no administrator, but must run in the session whose screens it changes.</summary>
public static class DisplayTopology
{
    public static SavedTopology Capture()
    {
        var (paths, modes) = DisplayConfig.Query(activeOnly: true);
        return new SavedTopology(DisplayConfig.ToBytes<DISPLAYCONFIG_PATH_INFO>(paths), DisplayConfig.ToBytes<DISPLAYCONFIG_MODE_INFO>(modes));
    }

    /// <summary>The desktops on now, by GDI name.</summary>
    public static List<SourceRect> Sources()
    {
        var (paths, modes) = DisplayConfig.Query(activeOnly: true);
        var sources = new List<SourceRect>();
        foreach (var path in paths)
        {
            if (DisplayConfig.SourceMode(path, modes) is not { } mode)
                continue;

            var name = DisplayConfig.SourceName(path.sourceInfo.adapterId, path.sourceInfo.id);
            if (name.Length > 0 && !sources.Any(s => s.Name == name))
                sources.Add(new SourceRect(name, mode.position.x, mode.position.y, (int)mode.width, (int)mode.height));
        }

        return sources;
    }

    /// <summary>Applies a layout from <see cref="TopologyLayout.Arrange"/> to the configuration active now.</summary>
    /// <exception cref="Win32Exception">Windows refused the configuration.</exception>
    public static void Apply(TopologyLayout layout)
    {
        var (paths, modes) = DisplayConfig.Query(activeOnly: true);
        var keep = new List<DISPLAYCONFIG_PATH_INFO>(paths.Length);
        foreach (var path in paths)
        {
            var name = DisplayConfig.SourceName(path.sourceInfo.adapterId, path.sourceInfo.id);
            if (layout.TurnedOff.Contains(name))
                continue;

            if (layout.Positions.TryGetValue(name, out var position) && path.sourceInfo.modeInfoIdx is var index && index < modes.Length)
            {
                ref var source = ref modes[index].sourceMode;
                source.position.x = position.Left;
                source.position.y = position.Top;
            }

            keep.Add(path);
        }

        DisplayConfig.Apply(keep.ToArray(), modes);
    }

    /// <summary>Puts a captured configuration back, or the layout Windows remembers when that one no longer fits the monitors connected.</summary>
    public static void Restore(SavedTopology saved)
    {
        try
        {
            DisplayConfig.Apply(DisplayConfig.FromBytes<DISPLAYCONFIG_PATH_INFO>(saved.Paths), DisplayConfig.FromBytes<DISPLAYCONFIG_MODE_INFO>(saved.Modes));
        }
        catch (Win32Exception)
        {
            DisplayConfig.ApplyRemembered();
        }
    }
}

/// <summary>
/// While a session streams some monitors, only those show the desktop: the others turn off, and Windows moves their
/// windows onto the ones still on. The configuration before is kept in a file until it is restored, so a host that
/// crashed or lost power puts it back with <see cref="RecoverLeftover"/> when it next starts.
/// </summary>
public sealed class DisplayTakeover : IDisposable
{
    private readonly string _stateFile;
    private readonly SavedTopology _saved;
    private bool _released;

    private DisplayTakeover(string stateFile, SavedTopology saved)
    {
        _stateFile = stateFile;
        _saved = saved;
    }

    /// <summary>Saves the configuration, then applies <paramref name="layout"/>.</summary>
    /// <exception cref="Win32Exception">Windows refused the layout; nothing changed.</exception>
    public static DisplayTakeover Begin(string stateFile, TopologyLayout layout)
    {
        var saved = DisplayTopology.Capture();
        JsonFile.Save(stateFile, saved, TakeoverJson.Default.SavedTopology);
        try
        {
            DisplayTopology.Apply(layout);
        }
        catch
        {
            File.Delete(stateFile);
            throw;
        }

        return new DisplayTakeover(stateFile, saved);
    }

    /// <summary>Restores what a takeover that never released left behind; true when there was one.</summary>
    public static bool RecoverLeftover(string stateFile)
    {
        if (JsonFile.Load(stateFile, TakeoverJson.Default.SavedTopology) is not { } saved)
            return false;

        DisplayTopology.Restore(saved);
        File.Delete(stateFile);
        return true;
    }

    /// <summary>Puts the configuration from before back; once.</summary>
    public void Dispose()
    {
        if (_released)
            return;

        _released = true;
        DisplayTopology.Restore(_saved);
        File.Delete(_stateFile);
    }
}

[JsonSerializable(typeof(SavedTopology))]
internal sealed partial class TakeoverJson : JsonSerializerContext;
